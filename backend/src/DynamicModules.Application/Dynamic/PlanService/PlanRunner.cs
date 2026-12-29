using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Plans;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 計畫執行（s4p 設計 §8.2）：檢查權限與可用性、算出每個對象的建議、以執行者身分直接呼叫新增 handler 建單，最後持寫入許可寫一筆執行紀錄。
/// 在新增執行紀錄的 handler 階段、同一個交易與 DI scope 內跑完；寫入後階段由外層對「紀錄＋產出」一起各跑一次。
/// </summary>
public class PlanRunner(
    PlanCatalog catalog, PlanAccess access, PlanAvailability availability, PlanSupplyReader reader, PlanWritePermit permit, PlanRunState state,
    IModuleRepository modules, IRecordRepository records, FieldTypeRegistry registry, IBusinessTime time, IPolicyReader policies,
    IRequestHandler<CreateRecordRequest, ServiceResult> create, ReferenceValidator references, ICurrentUser user, ISystemIdentity system,
    IUnitOfWork uow, IMessageCatalog messages, RequestLocale locale, CachedSystemPolicy systemPolicy)
{
    /// <summary>條件引用的欄位或選項已失效。</summary>
    private sealed class BrokenConditionException : Exception;

    /// <summary>加總超出數字欄位能精確存的範圍：記不進執行紀錄。</summary>
    private sealed class AmountOverflowException(I18nText module) : Exception
    {
        public I18nText Module { get; } = module;
    }

    /// <summary>一個對象的計算結果；列進紀錄的才會有。</summary>
    private sealed class Line
    {
        public required long Subject { get; init; }
        public required IReadOnlyDictionary<string, JsonElement?> Values { get; init; }
        public required decimal Threshold { get; init; }
        public decimal? Lot { get; init; }
        public required IReadOnlyDictionary<string, decimal?> Supply { get; init; }
        public decimal? Total { get; init; }
        public required string Result { get; init; }
        public List<string> Notes { get; } = [];
        public decimal? Qty { get; set; }
        public PlanOutputDef? Output { get; init; }
        public long? Unit { get; set; }
        public decimal? UnitQty { get; set; }
        public string? OutputTitle { get; set; }
        public long? OutputId { get; set; }
    }

    /// <param name="note">使用者填的備註（唯一可以自帶的欄位）。</param>
    /// <returns>寫好的執行紀錄（表頭），或要直接回的失敗。</returns>
    public async Task<(Record? Run, ServiceResult? Failure)> RunAsync(string planKey, JsonElement? note, CancellationToken ct)
    {
        var started = time.Now;
        var scheduled = state.ScheduledDate is not null;
        var date = state.ScheduledDate ?? time.Today;
        var resolution = await catalog.FindAsync(planKey, ct);
        if (resolution.Plan is not { } plan) return (null, PlanMessages.Unavailable((object?)resolution.Broken ?? planKey));

        var supply = await availability.CountedAsync(plan, ct);
        try
        {
            var missing = await access.MissingAsync(plan, supply, m => availability.UsableAsync(m, ct), ct);
            if (missing.Count > 0) return (null, PlanMessages.Forbidden(missing));
            var needs = await availability.TraceNeedsAsync(supply, ct);
            if (await availability.CheckAsync(plan, supply, needs, ct) is { } unavailable) return (null, unavailable);
            var (amounts, failure) = await reader.ReadAsync(plan, supply, needs, date, ct);
            if (failure is not null) return (null, failure);
            var (lines, checkedCount, below) = await ComputeAsync(plan, amounts!, date, ct);

            var outputs = new List<(PlanOutputDef Def, long Id, string Title, List<Line> Lines)>();
            var chunks = await SplitAsync(plan, lines, ct);
            state.OutputCount = chunks.Count;
            foreach (var (def, chunk) in chunks)
            {
                var (id, title, rejected) = await ProduceAsync(def, chunk, date, ct);
                if (rejected is not null) return (null, rejected);
                foreach (var l in chunk) (l.OutputId, l.OutputTitle) = (id, title);
                outputs.Add((def, id, title!, chunk));
            }
            return await WriteAsync(plan, note, lines, checkedCount, below, outputs, scheduled, date, started, ct);
        }
        catch (AllocationService.AllocationIndexIncompleteException)
        {
            return (null, PlanMessages.IndexIncomplete(supply.First(s => s.IsBalance).Module?.NameI18n ?? plan.App.NameI18n));
        }
        catch (AmountOverflowException e)
        {
            return (null, PlanMessages.AmountOverflow(e.Module));
        }
        catch (BrokenConditionException)
        {
            return (null, PlanMessages.Unavailable(plan.Subject.NameI18n));
        }
    }

    // ---- 計算 ----

    private async Task<(List<Line> Lines, int Checked, int Below)> ComputeAsync(ResolvedPlan plan, List<PlanSupply> supply, DateOnly date, CancellationToken ct)
    {
        var userIds = await modules.ListUserIdsAsync(ct);
        Func<IReadOnlyDictionary<string, JsonElement?>, bool> Condition(JsonElement? when)
        {
            if (when is not { } json) return _ => true;
            var parsed = ConditionParser.Parse(json, plan.Subject, registry, ConditionUsage.Rule, userIds);
            // 條件引用的欄位或選項失效：不能當成立也不能當不成立（會少列或多買），整次不執行
            if (parsed.Node is not { } node) throw new BrokenConditionException();
            return values => ConditionEvaluator.Evaluate(node, values, registry, date);
        }
        var where = Condition(plan.Where);
        var outputs = plan.Outputs.Select(o => (Def: o, When: Condition(o.When))).ToList();
        var otherwise = plan.Otherwise.Select(o => (When: Condition(o.When), o.Result)).ToList();
        // 每個產出用自己宣告的單位與換算欄位：讀同一個模組、不同欄位時不能互相代用
        var units = new Dictionary<PlanUnit, UnitTable>(ReferenceEqualityComparer.Instance);
        foreach (var unit in plan.Outputs.Select(o => o.Unit).OfType<PlanUnit>()) units[unit] = await UnitTable.LoadAsync(unit, records, ct);

        var subjects = (await records.ListLiveValuesAsync(plan.Subject.Id, ct)).Select(r => (r.Id, Values: RecordValueProcessor.Parse(r.ValuesJson)))
            .Where(r => where(r.Values)).ToList();
        var lines = new List<Line>();
        var below = 0;
        foreach (var (id, values) in subjects)
        {
            var threshold = PlanJson.Number(values.GetValueOrDefault(plan.Threshold.Key)) ?? 0;
            // 小於等於 0 的批量當成空白（補到門檻）
            var lot = plan.Lot is { } lotField && PlanJson.Number(values.GetValueOrDefault(lotField.Key)) is { } size and > 0 ? size : (decimal?)null;
            var incomplete = supply.Any(s => s.Incomplete.Contains(id));
            var onBalance = supply.Where(s => s.Source.IsBalance).Sum(s => s.Amounts.GetValueOrDefault(id));
            var isBelow = onBalance < threshold;
            if (isBelow) below++;
            if (!isBelow && !incomplete) continue;   // 結果明細只列低於門檻的（runLog.rows＝belowMin）；算不出數量的一定要列，否則看不到原因

            var total = supply.Sum(s => s.Amounts.GetValueOrDefault(id));
            if (!PlanMath.IsStorable(total) || supply.Any(s => !PlanMath.IsStorable(s.Amounts.GetValueOrDefault(id))))
                throw new AmountOverflowException(supply.MaxBy(s => Math.Abs(s.Amounts.GetValueOrDefault(id)))!.Source.Module!.NameI18n);
            var needed = total < threshold;
            var output = needed && !incomplete ? outputs.FirstOrDefault(o => o.When(values)).Def : null;
            var otherResult = needed && !incomplete && output is null ? otherwise.FirstOrDefault(o => o.When(values)).Result : null;
            var baseUnit = output?.Unit is { } u ? PlanJson.RefId(values.GetValueOrDefault(u.Fallback.Key)) : null;
            var baseUsable = output?.Unit is null || baseUnit is { } b && units[output.Unit].IsActive(b);
            var result = PlanMath.Decide(incomplete, needed, output is not null, otherResult, baseUsable);
            var line = new Line
            {
                Subject = id, Values = values, Threshold = threshold, Lot = lot, Result = result,
                Supply = supply.ToDictionary(s => s.Source.Code, s => s.Incomplete.Contains(id) ? null : (decimal?)s.Amounts.GetValueOrDefault(id)),
                Total = incomplete ? null : total, Output = result == PlanResults.Suggested ? output : null,
            };
            if (line.Output is { } o) Quantify(line, o, PlanMath.Suggest(threshold, lot, total), baseUnit, o.Unit is null ? null : units[o.Unit]);
            lines.Add(line);
        }
        return (lines, subjects.Count, below);
    }

    private static void Quantify(Line line, PlanOutputDef output, decimal suggested, long? baseUnit, UnitTable? units)
    {
        if (output.Unit is not { } unit)
        {
            line.Qty = PlanMath.RoundUp(suggested, ScaledNumber.ScaleOf(output.LineSet.Single(s => s.From == PlanValues.Qty).To));
            return;
        }
        var baseId = baseUnit!.Value;
        var baseDecimals = units!.Decimals(baseId);
        line.Qty = PlanMath.RoundUp(suggested, baseDecimals);
        // 沒指定產出單位、或就是基準單位：直接用基準單位，不算「改用」
        if (PlanJson.RefId(line.Values.GetValueOrDefault(unit.Field.Key)) is not { } wanted || wanted == baseId)
        {
            (line.Unit, line.UnitQty) = (baseId, line.Qty);
            return;
        }
        var quantity = PlanMath.InUnit(suggested, units.IsActive(wanted) ? units.Ratio(line.Subject, wanted) : null, units.Decimals(wanted), baseDecimals);
        (line.Unit, line.UnitQty) = (quantity.UseBase ? baseId : wanted, quantity.Quantity);
        if (quantity.Note is { } note) line.Notes.Add(note);
    }

    /// <summary>一個產出的單位主檔與換算明細（小型主檔，一次載入）。看的是候選：停用的單位、停用的換算都不能用，不管查不查得到比率。</summary>
    private sealed class UnitTable
    {
        private readonly Dictionary<long, (int Decimals, bool Active)> _units = [];
        private readonly Dictionary<(long Subject, long Unit), decimal> _ratios = [];

        public bool IsActive(long id) => _units.TryGetValue(id, out var u) && u.Active;
        public int Decimals(long id) => _units.TryGetValue(id, out var u) ? u.Decimals : 0;
        public decimal? Ratio(long subject, long unit) => _ratios.TryGetValue((subject, unit), out var r) ? r : null;

        public static async Task<UnitTable> LoadAsync(PlanUnit def, IRecordRepository records, CancellationToken ct)
        {
            var table = new UnitTable();
            foreach (var r in await records.ListLiveValuesAsync(def.Units.Id, ct))
            {
                var v = RecordValueProcessor.Parse(r.ValuesJson);
                table._units[r.Id] = (Math.Clamp((int)(PlanJson.Number(v.GetValueOrDefault(def.Decimals.Key)) ?? 0), 0, 6), PlanJson.IsTrue(v.GetValueOrDefault(def.Active.Key)));
            }
            foreach (var r in await records.ListLiveValuesAsync(def.Ratios.Id, ct))
            {
                var v = RecordValueProcessor.Parse(r.ValuesJson);
                if (PlanJson.IsTrue(v.GetValueOrDefault(def.RatioActive.Key)) && PlanJson.RefId(v.GetValueOrDefault(def.RatioSubject.Key)) is { } subject
                    && PlanJson.RefId(v.GetValueOrDefault(def.RatioUnit.Key)) is { } unit && PlanJson.Number(v.GetValueOrDefault(def.Ratio.Key)) is { } ratio and > 0)
                    table._ratios[(subject, unit)] = ratio;
            }
            return table;
        }
    }

    // ---- 產出 ----

    /// <summary>每個產出一張；宣告超過就分張（split）時依目標明細的列數上限切開，先依排序欄位（空白排最後）、再依對象。</summary>
    private async Task<List<(PlanOutputDef Def, List<Line> Lines)>> SplitAsync(ResolvedPlan plan, List<Line> lines, CancellationToken ct)
    {
        var result = new List<(PlanOutputDef, List<Line>)>();
        foreach (var def in plan.Outputs)
        {
            var mine = lines.Where(l => ReferenceEquals(l.Output, def)).ToList();
            if (mine.Count == 0) continue;
            if (def.Decl.Overflow != PlanOutputs.Split) { result.Add((def, mine)); continue; }
            var ordered = def.OrderBy is not { } by ? mine.OrderBy(l => l.Subject)
                : mine.Select(l => (Line: l, Key: SortKey(l.Values.GetValueOrDefault(by.Key)))).OrderBy(x => x.Key is null ? 1 : 0)
                    .ThenBy(x => x.Key, Comparer<object?>.Create(Compare)).ThenBy(x => x.Line.Subject).Select(x => x.Line);
            result.AddRange(ordered.Chunk(await policies.IntAsync(PolicyCatalog.RecordMaxDetailRows, def.Lines.Id, ct)).Select(c => (def, c.ToList())));
        }
        return result;
    }

    private static object? SortKey(JsonElement? v) => v switch
    {
        { ValueKind: JsonValueKind.Number } n => n.GetDecimal(),
        { ValueKind: JsonValueKind.String } s => s.GetString() is { Length: > 0 } text ? text : null,
        _ => null,
    };

    private static int Compare(object? a, object? b) => (a, b) switch
    {
        (decimal x, decimal y) => x.CompareTo(y),
        _ => string.CompareOrdinal(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture)),
    };

    private async Task<(long Id, string? Title, ServiceResult? Failure)> ProduceAsync(PlanOutputDef def, List<Line> lines, DateOnly date, CancellationToken ct)
    {
        var header = def.Set.ToDictionary(s => s.To.Key, s => (JsonElement?)DateValue(date));
        var rows = new List<DetailRowInput>();
        foreach (var line in lines)
        {
            var values = new Dictionary<string, JsonElement?>();
            foreach (var s in def.LineSet)
                values[s.To.Key] = s.From switch
                {
                    PlanValues.Subject => Json(line.Subject),
                    PlanValues.Qty => Json(line.UnitQty ?? line.Qty),
                    PlanValues.Unit => Json(line.Unit),
                    PlanValues.Date => DateValue(date),
                    _ => await CarriedAsync(s, line.Values.GetValueOrDefault(s.Source!.Key), ct),
                };
            rows.Add(new DetailRowInput(null, values, null, SystemKeys: SystemKeys(def.LineSet)));
        }
        var created = await create.Handle(new CreateRecordRequest(def.Target.Key, header, null,
            new Dictionary<string, List<DetailRowInput>> { [def.Lines.Key] = rows }, SystemKeys(def.Set)), ct);
        if (!created.IsCreated || created.Data is not DynamicRecordResponse response) return (0, null, Rejected(def, created));
        await uow.CommitAsync(ct);
        return await VerifyAsync(def, lines, response.Id, ct) is { } title ? (response.Id, title, null) : (0, null, Rejected(def, null));
    }

    /// <summary>只有欄位定義本身唯讀的才由計畫當系統填入；其他照執行者的寫入權走一般新增。</summary>
    private static HashSet<string> SystemKeys(IReadOnlyList<PlanSetField> set) => set.Where(s => s.To.Config.ReadOnly).Select(s => s.To.Key).ToHashSet();

    /// <summary>帶參照值：對方已不符合目標欄位的守衛（例：已停用）就留空，由人補，不讓整次執行失敗。</summary>
    private async Task<JsonElement?> CarriedAsync(PlanSetField set, JsonElement? value, CancellationToken ct) =>
        set.To.Type == FieldType.Reference && PlanJson.RefId(value) is { } id
        && (await references.RejectedByGuardAsync(set.To, id.ToString(CultureInfo.InvariantCulture), ct)).Rejected ? null : value;

    /// <summary>
    /// 產出存不進去：一律 409、代碼 PlanOutputRejected。原因是執行者自己權限內的驗證訊息，手動執行時附上；
    /// 排程的失敗紀錄只取代碼與模組名稱（可能帶記錄的值，不寫進紀錄與通知）。
    /// </summary>
    private ServiceResult Rejected(PlanOutputDef def, ServiceResult? result)
    {
        var context = locale.Current;
        var why = result is null ? null
            : result.IsInvalid ? string.Join(messages.Get(context, MessageText.ListSeparator), result.ErrorsIn(messages, context).SelectMany(e => e.Value).Distinct())
            : result.MessageIn(messages, context);
        return ServiceResult.Conflict(string.IsNullOrEmpty(why) ? MessageRef.Of(MessageText.PlanOutputRejected, def.Target.NameI18n)
            : MessageRef.Of(MessageText.PlanOutputRejectedWhy, def.Target.NameI18n, why), MessageText.PlanOutputRejected, new PlanRejectedOutput(def.Target.NameI18n));
    }

    /// <summary>重讀存下的明細：對象、數量、單位要和計畫的一樣（沒有被規則或預設改掉），否則整筆不做。回單據的標題；不同時 null。</summary>
    private async Task<string?> VerifyAsync(PlanOutputDef def, List<Line> lines, long id, CancellationToken ct)
    {
        if (await records.GetAsync(id, ct) is not { } header) return null;
        var parent = Domain.Modules.ModuleRelations.DetailFieldOf(def.Lines)!;
        string? KeyOf(string from) => def.LineSet.FirstOrDefault(s => s.From == from)?.To.Key;
        var (subject, qty, unit) = (KeyOf(PlanValues.Subject)!, KeyOf(PlanValues.Qty)!, KeyOf(PlanValues.Unit));
        var stored = (await records.ListByRefAsync(parent.Id, id.ToString(CultureInfo.InvariantCulture), ct)).Select(r => RecordValueProcessor.Parse(r.ValuesJson))
            .Select(v => (PlanJson.RefId(v.GetValueOrDefault(subject)), PlanJson.Number(v.GetValueOrDefault(qty)), unit is null ? null : PlanJson.RefId(v.GetValueOrDefault(unit))));
        var expected = lines.Select(l => ((long?)l.Subject, l.UnitQty ?? l.Qty, l.Unit));
        return stored.Order().SequenceEqual(expected.Order()) ? header.Title : null;
    }

    // ---- 紀錄 ----

    private async Task<(Record? Run, ServiceResult? Failure)> WriteAsync(
        ResolvedPlan plan, JsonElement? note, List<Line> lines, int checkedCount, int below,
        List<(PlanOutputDef Def, long Id, string Title, List<Line> Lines)> outputs, bool scheduled, DateOnly date, DateTime started, CancellationToken ct)
    {
        var log = plan.Log;
        var header = HeaderValues(log, scheduled, date, started, log.Succeeded);
        header[log.Note.Key] = note;
        header[log.Checked.Key] = Json(checkedCount);
        header[log.Below.Key] = Json(below);
        header[log.Suggested.Key] = Json(lines.Count(l => l.Output is not null));
        header[log.OutputCount.Key] = Json(outputs.Count);
        header[log.Outputs.Key] = outputs.Count == 0 ? null : JsonSerializer.SerializeToElement(string.Join("\n", outputs.Select(o => o.Title)));
        var rows = lines.Select(l =>
        {
            var v = new Dictionary<string, JsonElement?>
            {
                [log.Subject.Key] = Json(l.Subject), [log.Threshold.Key] = Json(l.Threshold), [log.Total.Key] = Json(l.Total), [log.Qty.Key] = Json(l.Qty),
                [log.Result.Key] = Option(log.Results[l.Result]),
                [log.Notes.Key] = l.Notes.Count == 0 ? null : JsonSerializer.SerializeToElement(l.Notes.Select(n => PlanSupplyReader.OptionValue(log.Results[n]))),
                [log.Output.Key] = l.OutputTitle is null ? null : JsonSerializer.SerializeToElement(l.OutputTitle),
            };
            if (log.Lot is { } lot) v[lot.Key] = Json(l.Lot);
            if (log.Unit is { } unit) v[unit.Key] = Json(l.Unit);
            if (log.UnitQty is { } unitQty) v[unitQty.Key] = Json(l.UnitQty);
            foreach (var (code, field) in log.Supply) v[field.Key] = Json(l.Supply.GetValueOrDefault(code));
            return v;
        }).ToList();
        var (run, lineIds, failure) = await InsertAsync(log, header, rows, ct);
        if (failure is not null) return (null, failure);
        // 存檔順序就是送出順序：第 i 筆明細對第 i 個對象
        foreach (var o in outputs)
            state.Pending.Add(new PendingPlanOutput(plan.Key, run!.Id, o.Def.Target, o.Id, o.Lines.Select(l => lineIds[lines.IndexOf(l)]).ToList()));
        return (run, null);
    }

    private Dictionary<string, JsonElement?> HeaderValues(PlanRunLog log, bool scheduled, DateOnly date, DateTime started, long status) => new()
    {
        [log.Status.Key] = Option(status), [log.Trigger.Key] = Option(scheduled ? log.Scheduled : log.Manual), [log.Date.Key] = DateValue(date),
        [log.StartedAt.Key] = Moment(started), [log.FinishedAt.Key] = Moment(time.Now),
    };

    /// <summary>排程的失敗紀錄（D-59）：以系統身分、只寫表頭；原因是允許清單內的訊息，文字用系統預設語系。</summary>
    public async Task<(long? RunId, ServiceResult? Failure)> WriteFailureAsync(ResolvedPlan plan, MessageRef reason, DateOnly date, CancellationToken ct)
    {
        var header = HeaderValues(plan.Log, scheduled: true, date, time.Now, plan.Log.Failed);
        header[plan.Log.Reason.Key] = JsonSerializer.SerializeToElement(reason.Resolve(messages, locale.SystemDefault));
        var (run, _, failure) = await InsertAsync(plan.Log, header, [], ct);
        return (run?.Id, failure);
    }

    /// <summary>持寫入許可、以系統身分走一般新增（編號、索引、歷程、必填都照跑），擁有者是執行者。</summary>
    private async Task<(Record? Run, List<long> LineIds, ServiceResult? Failure)> InsertAsync(
        PlanRunLog log, Dictionary<string, JsonElement?> header, List<Dictionary<string, JsonElement?>> rows, CancellationToken ct)
    {
        using var _ = permit.Grant(log);
        using var __ = system.Enter(user.UserId);
        var input = rows.Select(r => new DetailRowInput(null, r, null, SystemKeys: r.Keys.ToHashSet())).ToList();
        var created = await create.Handle(new CreateRecordRequest(log.Header.Key, header, null,
            input.Count == 0 ? null : new Dictionary<string, List<DetailRowInput>> { [log.Lines.Key] = input }, header.Keys.ToHashSet()), ct);
        if (!created.IsCreated || created.Data is not DynamicRecordResponse response) return (null, [], created);
        await uow.CommitAsync(ct);
        var run = await records.GetAsync(response.Id, ct) ?? throw new InvalidOperationException("執行紀錄剛寫入卻讀不到");
        var saved = (await records.ListByRefAsync(log.LinesParent.Id, run.Id.ToString(CultureInfo.InvariantCulture), ct)).OrderBy(r => r.Id).ToList();
        // 一個對象一列：依對象對回送出的順序，不假設 Id 的配發順序
        var bySubject = saved.ToDictionary(r => PlanJson.RefId(RecordValueProcessor.Parse(r.ValuesJson).GetValueOrDefault(log.Subject.Key)) ?? 0, r => r.Id);
        permit.Written([run.Id, .. saved.Select(r => r.Id)]);
        return (run, rows.Select(r => bySubject[PlanJson.RefId(r[log.Subject.Key]) ?? 0]).ToList(), null);
    }

    private static JsonElement? Json(decimal? v) => v is { } d ? JsonSerializer.SerializeToElement(d) : null;
    private static JsonElement? Json(long? v) => v is { } l ? JsonSerializer.SerializeToElement(l) : null;
    private static JsonElement? Json(int v) => JsonSerializer.SerializeToElement(v);
    private static JsonElement? Json(long v) => JsonSerializer.SerializeToElement(v);
    private static JsonElement? Json(decimal v) => JsonSerializer.SerializeToElement(v);
    private static JsonElement Option(long id) => JsonSerializer.SerializeToElement(PlanSupplyReader.OptionValue(id));
    private static JsonElement DateValue(DateOnly d) => JsonSerializer.SerializeToElement(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    private JsonElement Moment(DateTime wall) =>
        JsonSerializer.SerializeToElement(wall.ToString("yyyy-MM-dd\\THH:mm:ss", CultureInfo.InvariantCulture) + PolicyCatalog.FormatUtcOffset(systemPolicy.BusinessOffset));
}
