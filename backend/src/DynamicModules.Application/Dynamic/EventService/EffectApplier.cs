using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.OpsService.RulePause;
using DynamicModules.Application.Dynamic.LedgerService;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>某個事件被某筆來源記錄觸發後，要執行效果所需的一切。Source 是寫入後的來源值。</summary>
public sealed record EffectRun(
    ModuleEvent Event, Module SourceModule, long SourceRecordId, string OwnerUserId,
    IReadOnlyDictionary<string, JsonElement?> Source, int Depth)
{
    /// <summary>變更再確認（s2f §6.3）的補建：只有這條路徑略過數量歸零的列；首次確認、補連動照原規則逐列建立。</summary>
    public bool AmendReconfirm { get; init; }
}

/// <summary>執行事件的效果（設計 §4.1、§4.4、§6.5）：create、update、reverse、custom。失敗回傳非 null 的 ServiceResult，整筆請求回滾。</summary>
public partial class EffectApplier(
    IModuleRepository modules, IRecordRepository records, IEventFactRepository facts, ILedgerRepository ledgers,
    LedgerReverser reverser, IEffectHandlerRegistry handlers, EffectWriter writer, IOperationContext operation,
    Common.Time.IBusinessTime time, IUnitOfWork uow, IDatabaseErrors errors, IPolicyReader policies,
    ConversionService.ConversionLineFilter lineFilter, AllocationService.AvailabilityCalculator availability, RequestLocale locale,
    MatchDisclosure disclosure, WorkCalendarService.FormulaEnvSource envs, References.LookupReader lookups, IEventRepository events,
    Common.Visibility.IRecordGate gate, IRecordDeleteBatchRepository deleteBatches, TimeProvider clock)
{
    private IEventFactRepository Facts => facts;
    // 給 EffectApplier.Lines.cs（s3c K-01、K-02）用
    private References.LookupReader Lookups => lookups;
    private MatchDisclosure Disclosure => disclosure;
    private IPolicyReader Policies => policies;
    private IRecordDeleteBatchRepository DeleteBatches => deleteBatches;
    private TimeProvider Clock => clock;
    private IUnitOfWork Uow => uow;
    // 給 EffectApplier.Allocation.cs（s2g4 claim／release）用：主建構式參數只在宣告它的這一段可見
    private IRecordRepository Records => records;
    private IModuleRepository Modules => modules;
    private EffectWriter Writer => writer;
    private Common.Time.IBusinessTime Time => time;
    private AllocationService.AvailabilityCalculator Availability => availability;

    public async Task<ServiceResult?> ApplyAsync(EffectRun run, CancellationToken ct)
    {
        _asResults.Clear();
        foreach (var fx in run.Event.Definition.Effects)
        {
            ForgetViaReads();
            var failure = fx.Kind switch
            {
                "create" => await CreateAsync(run, fx, ct),
                "update" => await UpdateAsync(run, fx, ct),
                "reverse" => await ReverseAsync(run, fx, ct),
                "custom" => await CustomAsync(run, fx, ct),
                EventEffect.ClaimKind => await AllocationSafeAsync(() => ClaimAsync(run, fx, ct)),
                EventEffect.ReleaseKind => await AllocationSafeAsync(() => ReleaseAsync(run, fx, ct)),
                _ => ServiceResult.Conflict($"未知的效果種類 {fx.Kind}", RuleErrorCodes.EffectUnknownKind)
            };
            // 逐列條件判斷不到（s2e §4.10）：訊息本身已指出自動動作與列次，不再包一層
            if (failure is { Code: MessageText.EventEachValueMissing or MessageText.AllocationShort or MessageText.MatchExists }) return failure;
            // 取值鏈與查表（s3c K-02）：訊息本身已指出自動動作與欄位或查表模組，不再包一層（保留多語）
            if (failure?.MessageKey is MessageText.EventLookupDuplicate or MessageText.EventValueMissing) return failure;
            if (failure is not null) return await WrapAsync(run, fx, failure, ct);
        }
        return null;
    }

    private async Task<ServiceResult> WrapAsync(EffectRun run, EventEffect fx, ServiceResult inner, CancellationToken ct)
    {
        // 欄位層的錯誤（鍵是目標欄位，明細同步時是「details.模組[列].欄位」）包成整筆訊息後看不出是哪一欄：把目標欄位的名稱放在前面（s4p3 T-P43 (f)）；原文已帶名稱就不重複
        var target = inner.Message is null && fx.TargetModuleKey is { } key ? await modules.GetByKeyAsync(key, includeChildren: true, ct) : null;
        // 欄位名稱只給看得到那個欄位的操作者
        var view = target is null ? null : await gate.OpenForMessageAsync(target, ct);
        var labels = view?.Module.Blocks.SelectMany(b => b.Fields).Where(view.CanSee).ToDictionary(f => f.Key, f => f.LabelI18n.Resolve(locale.Current)) ?? [];
        string Named(string field, string text) =>
            labels.TryGetValue(field[(field.LastIndexOf('.') + 1)..], out var label) && !text.Contains(label) ? $"「{label}」{text}" : text;
        var reason = inner.Message ?? string.Join("；", inner.Errors.SelectMany(e => e.Value.Select(v => Named(e.Key, v))));
        var message = $"自動動作「{run.Event.Key}」的效果「{fx.Code}」失敗：{reason}";
        return inner.IsInvalid
            ? ServiceResult.Invalid(new Dictionary<string, string[]> { [RecordValueProcessor.RecordErrorKey] = [message] })
            : ServiceResult.Conflict(message, inner.Code);   // 內層的公開錯誤碼原樣保留（如 AutoTransitionManual）；要不要記規則維運事件由 EventStage 另判
    }

    // ---- create ----

    /// <summary>一列要建立的內容：ItemKey 是事實的列鍵（沒有 each 時 0），LineValues、LineModule 是明細列（沒有 each 時 null）。</summary>
    public sealed record PlannedLine(long ItemKey, IReadOnlyDictionary<string, JsonElement?>? LineValues, Module? LineModule);

    /// <summary>
    /// 這次會建立的列（s2e §4.10、§4.14：一般觸發與補連動共用同一個判斷）：依目前的列與 eachWhere，扣掉已有事實的列與已有追溯的列（$row）。
    /// 失敗（明細模組不見、列數超量、eachWhere 判斷不到且 onEmpty: fail）回 Failure；<paramref name="lenient"/> 時判斷不到的列算成「會建立」、不報錯（補連動的前提判斷用）。
    /// </summary>
    public async Task<(List<PlannedLine> Lines, ServiceResult? Failure)> PlanCreateAsync(
        EffectRun run, EventEffect fx, Module target, CancellationToken ct, bool lenient = false)
    {
        var planned = new List<PlannedLine>();
        if (string.IsNullOrEmpty(fx.Each))
        {
            if (await facts.FindAsync(run.Event.Key, fx.Code, run.SourceRecordId, 0, ct) is null) planned.Add(new PlannedLine(0, null, null));
            return (planned, null);
        }
        var details = await modules.ListDetailModulesAsync(run.SourceModule.Key, ct);
        var (child, parentField) = details.FirstOrDefault(d => d.Child.Key == fx.Each);
        List<Record> rows;
        if (child is not null)
            rows = (await records.ListByRefAsync(parentField.Id, run.SourceRecordId.ToString(CultureInfo.InvariantCulture), ct))
                .Where(r => !r.DeleteFlag).OrderBy(r => r.Id).ToList();
        else
        {
            // 逐子表列（s2g5 C-05）：each 是某個明細模組的子表；依明細列、再依子表列 Id 排序
            (child, rows) = await SubLineRowsAsync(run, details, fx.Each!, ct);
            if (child is null) return (planned, ServiceResult.Conflict($"來源沒有明細模組「{fx.Each}」", RuleErrorCodes.EffectMissingDetail));
        }
        var childModule = (await modules.GetByIdAsync(child.Id, includeChildren: true, ct))!;
        var maxEachRows = await policies.IntAsync(PolicyCatalog.EventMaxEachRows, null, ct);
        if (rows.Count > maxEachRows) return (planned, ServiceResult.Conflict(EventMessages.TooManyEachRows(maxEachRows), RuleErrorCodes.EffectTooManyRows));

        // $row 寫的追溯欄位：已有未刪除、不在取消類的目標指向這一列就略過（補連動前生管已手動挑列，T-31）
        var rowField = (fx.Set ?? []).FirstOrDefault(x => x.From is { Row: true, Side: "line" })?.To;
        var missing = new List<MissingEach>();
        // 逐列要看的東西都先一次讀完，查詢次數不隨列數成長（#589：讀記錄時補連動選項也走這裡）
        var recorded = (await facts.ListByEffectAsync(run.Event.Key, fx.Code, run.SourceRecordId, ct)).Select(f => f.ItemKey).ToHashSet();
        var pending = rows.Where(r => !recorded.Contains(r.Id)).ToList();
        await lineFilter.PreloadSystemAsync((fx.EachWhere ?? []).Select(ConditionOf).ToList(), childModule,
            pending.Select(r => RecordValueProcessor.Parse(r.ValuesJson)).ToList(), ct);
        var traced = rowField is { } traceField ? await TracedAsync(target, traceField, pending, ct) : [];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (recorded.Contains(row.Id)) continue;   // 已經記過，不重複
            var values = RecordValueProcessor.Parse(row.ValuesJson);
            // 變更再確認時宣告了歸零取消（s2f §6.3）：數量是 0 的列不補建（不先建再取消、不留下擋住日後重建的事實）
            if (run.AmendReconfirm && run.Event.Definition.Amend?.CancelWhenZero is { } zero && IsZero(values.GetValueOrDefault($"f_{zero.FieldId}"))) continue;
            var verdict = await EachWhereAsync(fx.EachWhere, childModule, values, ct);
            if (verdict is EachVerdict.Skip) continue;
            if (verdict is EachVerdict.Missing { } m)
            {
                if (lenient) { planned.Add(new PlannedLine(row.Id, values, childModule)); continue; }
                missing.Add(new MissingEach(i + 1, row.Id, values, m.Where));
                continue;
            }
            if (traced.Contains(row.Id.ToString(CultureInfo.InvariantCulture))) continue;
            planned.Add(new PlannedLine(row.Id, values, childModule));
        }
        if (missing.Count > 0) return (planned, await EachValueMissingAsync(run, childModule, missing, fx.EachWhere ?? [], ct));
        return (planned, null);
    }

    /// <summary>來源的某個明細模組底下名為 <paramref name="each"/> 的子表，與來源所有未刪除明細列的未刪除子表列。</summary>
    private async Task<(Module? Child, List<Record> Rows)> SubLineRowsAsync(
        EffectRun run, IReadOnlyList<(Module Child, Field ParentField)> details, string each, CancellationToken ct)
    {
        foreach (var (line, lineField) in details)
        {
            var (sub, subField) = (await modules.ListDetailModulesAsync(line.Key, ct)).FirstOrDefault(d => d.Child.Key == each);
            if (sub is null) continue;
            var lines = (await records.ListByRefAsync(lineField.Id, run.SourceRecordId.ToString(CultureInfo.InvariantCulture), ct))
                .Where(r => !r.DeleteFlag).OrderBy(r => r.Id).Select(r => r.Id.ToString(CultureInfo.InvariantCulture)).ToList();
            // 屬於哪一列明細，選列與排序都照索引命中的鍵，不看保存值（#596）
            var rows = await records.ListByRefKeyMatchesAsync(subField.Id, lines, ct);
            var order = lines.Select((k, i) => (k, i)).ToDictionary(x => x.k, x => x.i);
            return (sub, rows.OrderBy(m => order[m.RefKey]).ThenBy(m => m.Record.Id).Select(m => m.Record).ToList());
        }
        return (null, []);
    }

    /// <summary>命名結果（s2g5 C-08）：（名稱、列鍵）→ 記錄 Id；沒有 each 的結果列鍵是 0。每次 ApplyAsync 重建。</summary>
    private readonly Dictionary<(string Name, long ItemKey), long> _asResults = new();

    /// <summary>
    /// 新增依鍵比對（s2g5 C-08）：目標模組未刪除的記錄中，match 每個欄位都等於這次要寫入的值的第一筆（依 Id）。
    /// 有參照欄位時先依參照索引縮小範圍；值為空的欄位只比對同樣空白的記錄。
    /// </summary>
    private async Task<Record?> FindMatchAsync(Module target, EventMatch match, IReadOnlyDictionary<string, JsonElement?> values, CancellationToken ct)
    {
        var fields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var keyed = match.FieldIds.Where(fields.ContainsKey).Select(id => fields[id]).ToList();
        if (keyed.Count != match.FieldIds.Count) return null;
        static string? Norm(JsonElement? v) => v is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } e ? null
            : e.ValueKind == JsonValueKind.String ? e.GetString()
            : e.ValueKind == JsonValueKind.Number ? e.GetDecimal().ToString(CultureInfo.InvariantCulture)
            : e.ValueKind == JsonValueKind.Object ? Domain.FieldTypes.Handlers.ReferenceHandler.KeyOf(e) : e.GetRawText();
        var wanted = keyed.ToDictionary(f => f.Key, f => Norm(values.GetValueOrDefault(f.Key)));
        var byRef = keyed.FirstOrDefault(f => f.Type == FieldType.Reference && wanted[f.Key] is not null);
        IEnumerable<Record> candidates = byRef is not null
            ? await records.ListByRefAsync(byRef.Id, wanted[byRef.Key]!, ct)
            : await records.ListAllByModuleAsync(target.Id, ct);
        return candidates.Where(r => r.ModuleId == target.Id && !r.DeleteFlag).OrderBy(r => r.Id).FirstOrDefault(r =>
        {
            var v = RecordValueProcessor.Parse(r.ValuesJson);
            return keyed.All(f => Norm(v.GetValueOrDefault(f.Key)) == wanted[f.Key]);
        });
    }

    /// <summary>
    /// 撞號訊息（D-108）的 {f:欄位 Id} 換成比對到的記錄的值；參照欄位換成被參照記錄的標題，欄位不存在換成空字串。
    /// 揭露範圍（審查 R1、D-112）：比對鍵欄位的值是操作者自己這次要寫入的值，照常帶出；其他欄位只在原操作者看得到這筆記錄與該欄位時帶出，
    /// 參照欄位只在他看得到被參照記錄的標題時帶出，否則換成「…」。
    /// </summary>
    private async Task<I18nText> MatchMessageAsync(Module target, EventMatch match, I18nText message, Record found, CancellationToken ct)
    {
        var values = RecordValueProcessor.Parse(found.ValuesJson);
        var fields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        // 比對鍵以外的欄位只用範圍判斷那一次查詢讀到的值（#539），不用以系統身分比對到的那份
        var seen = await disclosure.SeenAsync(target, found, ct);
        var texts = new Dictionary<string, string>();
        foreach (var token in CheckService.CheckMessageFields.Tokens(message))
        {
            if (!long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || !fields.TryGetValue(id, out var field)) { texts[token] = ""; continue; }
            var own = match.FieldIds.Contains(id);
            JsonElement? v;
            if (own) v = values.GetValueOrDefault(field.Key);
            else if (seen?.Get(field).TryGet(out v) != true) { texts[token] = McpService.McpAuditSummary.Elided; continue; }
            texts[token] = v switch
            {
                { ValueKind: JsonValueKind.Number or JsonValueKind.String } when field.Type == FieldType.Reference
                    && long.TryParse(Domain.FieldTypes.Handlers.ReferenceHandler.KeyOf(v.Value), NumberStyles.None, CultureInfo.InvariantCulture, out var refId)
                    => await ReferencedTitleAsync(refId, ct),
                { ValueKind: JsonValueKind.String } s => s.GetString() ?? "",
                { ValueKind: JsonValueKind.Number } n => n.GetRawText(),
                _ => ""
            };
        }
        return new I18nText(message.Values.ToDictionary(kv => kv.Key,
            kv => CheckService.CheckMessageFields.Token().Replace(kv.Value, m => texts.GetValueOrDefault(m.Groups[1].Value, ""))));
    }

    /// <summary>被參照記錄的標題：原操作者看得到它與它的標題欄位才回，否則「…」。</summary>
    private async Task<string> ReferencedTitleAsync(long recordId, CancellationToken ct)
    {
        if (await records.GetAsync(recordId, ct) is not { } referenced) return "";
        var module = await modules.GetByIdAsync(referenced.ModuleId, includeChildren: true, ct);
        return module is null ? McpService.McpAuditSummary.Elided
            : await disclosure.TitleAsync(module, referenced, ct) ?? McpService.McpAuditSummary.Elided;
    }

    private async Task<ServiceResult?> CreateAsync(EffectRun run, EventEffect fx, CancellationToken ct)
    {
        var target = await modules.GetByKeyAsync(fx.TargetModuleKey!, includeChildren: true, ct);
        // 逐參照記錄的明細同步（s4p2 K-05）：目標是來源自己的明細模組
        if (fx.EachViaFieldId is not null)
            return target is null || !target.IsWritable()
                ? ServiceResult.Conflict($"目標模組「{fx.TargetModuleKey}」未啟用或已關閉", RuleErrorCodes.EffectTargetUnavailable)
                : await SyncViaAsync(run, fx, target, ct);
        if (target is null || !target.IsWritable()) return ServiceResult.Conflict($"目標模組「{fx.TargetModuleKey}」未啟用或已關閉", RuleErrorCodes.EffectTargetUnavailable);

        var (lines, failure) = await PlanCreateAsync(run, fx, target, ct);
        if (failure is not null) return failure;
        foreach (var (itemKey, lineValues, lineModule) in lines)
        {
            var (values, error) = await BuildValuesAsync(run, fx, target, lineModule, lineValues, ct, itemKey);
            if (error is not null) return ServiceResult.Conflict(error);

            if (fx.Match is { } match && await FindMatchAsync(target, match, values, ct) is { } found)
            {
                if (match.Mode == EventMatch.Reject)
                    // 審查 R1：命中的記錄原操作者看不到（或看不到標題）時，核心訊息不帶標題（D-112）
                    return ServiceResult.Conflict(match.Message is { } custom
                        ? MessageRef.Literal((await MatchMessageAsync(target, match, custom, found, ct)).Resolve(locale.Current))
                        : MessageRef.Of(MessageText.MatchExists, target.NameI18n,
                            await disclosure.TitleAsync(target, found, ct) ?? McpService.McpAuditSummary.Elided),
                        MessageText.MatchExists);
                // use：用現有的，不新建；事實照記（同一列不重複比對），命名結果指向它
                AddFact(run, fx, itemKey, found.Id);
                await CommitFactsAsync(ct);
                if (fx.As is { } usedName) _asResults[(usedName, itemKey)] = found.Id;
                continue;
            }

            // 明細樣板（s3c K-01）：表頭與明細在同一個建立請求寫入
            PlannedDetails? details = null;
            if (fx.Lines is { Count: > 0 })
            {
                var (planned, detailFailure) = await PlanDetailsAsync(run, fx, target, ct);
                if (detailFailure is not null) return detailFailure;
                details = planned;
            }
            var requiredMissing = new HashSet<string>();
            var created = await writer.CreateAsync(run.OwnerUserId, target.Key, values, details?.Rows is { Count: > 0 } rows ? rows : null, ct,
                requiredMissing: requiredMissing);
            if (await DetailEmptyRequiredAsync(run, details, created, ct) is { } emptyLine) return emptyLine;
            // 經 via 讀到空值被目標的必填擋下（s2e §4.11、§5.9）：是單據狀態不允許（主表沒填），整筆 409，不是使用者輸入錯誤的 400。
            // 只限每個錯誤欄位都是 via 讀空、且這次寫入必填（欄位定義或狀態必填，由建立流程收進 requiredMissing）；
            // 這種欄位上同時出現的其他錯誤（如 isNotEmpty 驗證）都源於同一個缺值，一併 409。
            // 選填欄位只有驗證失敗、或任一錯誤欄位不是 via 讀空，照舊 400
            var viaEmpty = ViaEmptyKeys(fx.Set, target, values);
            if (created is { IsSuccess: false, IsInvalid: true } && created.Errors.Count > 0
                && created.Errors.Keys.All(k => viaEmpty.Contains(k) && requiredMissing.Contains(k)))
                return await EmptyRequiredAsync(run, fx.Set, target, null, created, ct);
            if (!created.IsSuccess) return created;
            var createdId = ((RecordService.Data.DynamicRecordResponse)created.Data!).Id;
            if (fx.As is { } asName) _asResults[(asName, itemKey)] = createdId;
            AddFact(run, fx, itemKey, createdId);
            await CommitFactsAsync(ct);
        }
        return null;
    }

    /// <summary>
    /// 讀空被必填擋下的 409：有取值鏈或查表（s3c K-02）的欄位用「自動動作的某欄位沒有可用的值」（訊息只帶事件與欄位名稱），
    /// 其餘（經 via 讀空，或原操作者看不到那個欄位）照舊列出必填訊息，不帶欄位名稱。
    /// </summary>
    private async Task<ServiceResult> EmptyRequiredAsync(
        EffectRun run, IEnumerable<EventSet>? sets, Module target, long? targetId, ServiceResult created, CancellationToken ct)
    {
        var fields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var chained = (sets ?? []).Where(s => (s.Chain is not null || s.Lookup is not null) && fields.ContainsKey(s.To))
            .Select(s => fields[s.To]).FirstOrDefault(f => created.Errors.ContainsKey(f.Key));
        return chained is not null && await OperatorSeesAsync(target, targetId, chained, ct)
            ? ServiceResult.Conflict(MessageRef.Of(MessageText.EventValueMissing, run.Event.NameI18n, chained.LabelI18n))
            : ServiceResult.Conflict(string.Join("；", created.Errors.SelectMany(e => e.Value)));
    }

    /// <summary>目標欄位的名稱能不能寫進給原操作者的錯誤：新增看模組，回寫另要看得到那一筆（vg1 U4）。</summary>
    private async Task<bool> OperatorSeesAsync(Module target, long? targetId, Field field, CancellationToken ct) => targetId is { } id
        ? (await Common.Visibility.RecordGateMessages.FindForMessageAsync(gate, id, ct))?.CanSee(field) == true
        : (await gate.OpenForMessageAsync(target, ct))?.CanSee(field) == true;

    /// <summary>經 via 讀一層（includeVia）、取值鏈或查表（s3c K-02：全部來源空白）結果是空值的目的欄位鍵。</summary>
    private static HashSet<string> ViaEmptyKeys(IEnumerable<EventSet>? sets, Module target, IReadOnlyDictionary<string, JsonElement?> values, bool includeVia = true)
    {
        var fields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        return (sets ?? []).Where(s => ((includeVia && s.From?.ViaFieldId is not null) || s.Chain is not null || s.Lookup is not null) && fields.ContainsKey(s.To))
            .Select(s => fields[s.To].Key).Where(k => values.GetValueOrDefault(k) is null).ToHashSet();
    }

    private static bool IsZero(JsonElement? v) =>
        v is { ValueKind: JsonValueKind.Number } n ? n.GetDecimal() == 0
        : v is { ValueKind: JsonValueKind.String } s && decimal.TryParse(s.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d == 0;

    private abstract record EachVerdict
    {
        public sealed record Create : EachVerdict;
        public sealed record Skip : EachVerdict;
        public sealed record Missing(EventEachWhere Where) : EachVerdict;
    }

    /// <summary>逐列條件：依序判斷、短路；判斷不到時 onEmpty: fail 回 Missing，否則當不符合（pb1 D-10）。系統讀取、只讀一層（D-11）。</summary>
    private async Task<EachVerdict> EachWhereAsync(
        List<EventEachWhere>? eachWhere, Module lineModule, IReadOnlyDictionary<string, JsonElement?> values, CancellationToken ct)
    {
        foreach (var w in eachWhere ?? [])
        {
            var match = await lineFilter.EvaluateAsync(ConditionOf(w), lineModule, values, ct);
            if (match is null) return w.FailsOnEmpty ? new EachVerdict.Missing(w) : new EachVerdict.Skip();
            if (match is false) return new EachVerdict.Skip();
        }
        return new EachVerdict.Create();
    }

    /// <summary>這些列裡已經有追溯的（未刪除、不在取消類的目標以追溯欄位指向它）列鍵，一次查完。</summary>
    private async Task<HashSet<string>> TracedAsync(Module target, long traceFieldId, IReadOnlyList<Record> lines, CancellationToken ct)
    {
        if (lines.Count == 0) return [];
        var found = await records.ListByRefKeyMatchesAsync(traceFieldId, lines.Select(r => r.Id.ToString(CultureInfo.InvariantCulture)).ToList(), ct);
        // 指向哪一列看索引命中的鍵，不看保存值（和逐列單鍵查詢相同）
        return found.Where(m => !m.Record.DeleteFlag && m.Record.ModuleId == target.Id
                && target.Workflow?.IsCancelled(RecordValueProcessor.Parse(m.Record.ValuesJson)) != true)
            .Select(m => m.RefKey).ToHashSet();
    }

    /// <summary>逐列條件判斷不到的一列：Seq 是列次，Where 是第一個判斷不到的條件。</summary>
    private sealed record MissingEach(int Seq, long RowId, IReadOnlyDictionary<string, JsonElement?> Values, EventEachWhere Where);

    /// <summary>
    /// 409 EventEachValueMissing：{0} 自動動作名稱、{1}「表頭標題 #列次」（最多 20 列）、{2} 第一個判斷不到的條件「{模組}的「{欄位}」」。
    /// 任一列不能對操作者揭露（vg1 設計 §7.5）時整組改用通用句，錯誤代碼不變。
    /// </summary>
    private async Task<ServiceResult> EachValueMissingAsync(
        EffectRun run, Module lineModule, List<MissingEach> missing, IReadOnlyList<EventEachWhere> eachWhere, CancellationToken ct)
    {
        if (await DisclosableTitleAsync(run, lineModule, missing, eachWhere, ct) is not { } title)
            return ServiceResult.Conflict(MessageRef.Of(MessageText.EventEachValueMissingHidden, run.Event.NameI18n), MessageText.EventEachValueMissing);
        var parts = missing.Take(TraceService.TraceMessages.MaxListed).Select(m => MessageRef.Literal($"{title} #{m.Seq}")).ToList();
        if (missing.Count > TraceService.TraceMessages.MaxListed) parts.Add(MessageRef.Of(MessageText.TraceListMore, missing.Count));
        var where = missing[0].Where;
        var owner = lineModule;
        if (where.ViaFieldId is { } viaId && lineModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == viaId)?.Config.RefTarget?.Key is { } viaKey
            && await modules.GetByKeyAsync(viaKey, includeChildren: true, ct) is { } viaModule) owner = viaModule;
        var field = owner.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == where.FieldId);
        var fieldRef = MessageRef.Of(MessageText.EventEachValueField, owner.NameI18n, (object?)field?.LabelI18n ?? where.FieldId.ToString(CultureInfo.InvariantCulture));
        return ServiceResult.Conflict(
            MessageRef.Of(MessageText.EventEachValueMissing, run.Event.NameI18n, new MessageJoin(MessageText.ListSeparator, parts), fieldRef),
            MessageText.EventEachValueMissing);
    }

    /// <summary>
    /// 每一列缺值的原因都能對操作者揭露時回來源單據的標題，否則 null：來源單據與那些列看得到、整組條件的欄位都看得到、via 記錄都在範圍內。
    /// 看整組條件而不只看缺的那個：前面的條件成不成立會決定哪一列、哪個條件被列出。
    /// </summary>
    private async Task<string?> DisclosableTitleAsync(
        EffectRun run, Module lineModule, List<MissingEach> missing, IReadOnlyList<EventEachWhere> eachWhere, CancellationToken ct)
    {
        if (await records.GetAsync(run.SourceRecordId, ct) is not { } source
            || (await gate.SeeForMessageAsync(run.SourceModule, source, ct))?.Title is not { } title
            || await gate.OpenForMessageAsync(lineModule, ct) is not { } lines) return null;
        if ((await lines.ByIdsAsync(missing.Select(m => m.RowId).ToList(), ct)).Values.Any(r => r.State != Common.Visibility.LookupState.Visible)) return null;
        if (await lineFilter.OperatorAccessAsync(eachWhere.Select(ConditionOf).ToList(), lineModule, lines.CanSee, forMessage: true, ct) is not { } view) return null;
        await lineFilter.PreloadAsync(lineModule, view, missing.Select(m => m.Values), ct);
        foreach (var m in missing)
            if (!await lineFilter.ViaInScopeAsync(lineModule, view, m.Values, ct)) return null;
        return title;
    }

    private static ConversionLineWhere ConditionOf(EventEachWhere w) => new(w.ViaFieldId, w.FieldId, w.OptionIds) { Is = w.Is };

    /// <summary>
    /// 變更調和（s2f §6.3）用：以指定的來源表頭（<paramref name="run"/>.Source）與明細列算效果 set 的值；求值錯誤轉成 409（同 update 效果），
    /// 呼叫端自己只留 amend.set 的欄位。
    /// </summary>
    internal async Task<(Dictionary<string, JsonElement?> Values, ServiceResult? Error)> BuildSetValuesAsync(
        EffectRun run, EventEffect fx, Module target, Module lineModule, IReadOnlyDictionary<string, JsonElement?> lineValues, long itemKey, CancellationToken ct)
    {
        var (values, error) = await BuildValuesAsync(run, fx, target, lineModule, lineValues, ct, itemKey);
        return (values, error is null ? null : ServiceResult.Conflict(error));
    }

    private Task<(Dictionary<string, JsonElement?> Values, MessageRef? Error)> BuildValuesAsync(
        EffectRun run, EventEffect fx, Module target, Module? lineModule, IReadOnlyDictionary<string, JsonElement?>? lineValues, CancellationToken ct,
        long itemKey = 0) =>
        BuildSetsAsync(run, fx.Set ?? [], target, lineModule, lineValues, ct, itemKey);

    /// <summary>依 set 清單算目標的值（效果本身的 set，或 K-01 明細樣板的 set）。</summary>
    private async Task<(Dictionary<string, JsonElement?> Values, MessageRef? Error)> BuildSetsAsync(
        EffectRun run, IReadOnlyList<EventSet> sets, Module target, Module? lineModule, IReadOnlyDictionary<string, JsonElement?>? lineValues, CancellationToken ct,
        long itemKey = 0)
    {
        var fields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var values = new Dictionary<string, JsonElement?>();
        foreach (var set in sets)
        {
            if (!fields.TryGetValue(set.To, out var to)) return (values, $"目標欄位 {set.To} 已不存在");
            JsonElement? value = null;
            if (set.Chain is { } chain)
            {
                // 取值鏈（s3c K-02）：依序取第一個有值的來源；全部空白就留空，由目標欄位的必填檢查決定擋不擋。
                // 鏈裡有以觸發者身分的查表時，整條鏈的 from.via 也照觸發者讀（I-09），否則鏈的結果會透露觸發者讀不到的記錄
                var asUser = chain.Any(src => src.Lookup is { AsSystem: false });
                foreach (var source in chain)
                {
                    var (v, err) = await SourceValueAsync(run, source.From, source.Formula, source.Const, source.Lookup, to, lineModule, lineValues, itemKey, ct, asUser);
                    if (err is not null) return (values, err);
                    if (!IsBlank(v)) { value = v; break; }
                }
            }
            else
            {
                var (v, err) = await SourceValueAsync(run, set.From, set.Formula, set.Const, set.Lookup, to, lineModule, lineValues, itemKey, ct);
                if (err is not null) return (values, err);
                value = v;
            }
            if (value is { ValueKind: JsonValueKind.Null }) value = null;
            values[to.Key] = value;
        }
        return (values, null);
    }

    private static bool IsBlank(JsonElement? v) =>
        v is null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } || v is { ValueKind: JsonValueKind.String } s && string.IsNullOrEmpty(s.GetString());

    /// <summary>一個值來源（from、formula、const、lookup 擇一）的值。</summary>
    private async Task<(JsonElement? Value, MessageRef? Error)> SourceValueAsync(
        EffectRun run, EventFrom? from, EventFormula? formula, JsonElement? constant, EventLookup? lookup, Field to,
        Module? lineModule, IReadOnlyDictionary<string, JsonElement?>? lineValues, long itemKey, CancellationToken ct, bool asUser = false)
    {
        if (lookup is not null) return await LookupValueAsync(run, lookup, lineModule, lineValues, itemKey, ct);
        if (from is not null) return (await FromValueAsync(run, from, lineModule, lineValues, itemKey, ct, asUser), null);
        if (formula is not null)
        {
            var side = formula.Side == "line" ? lineModule : run.SourceModule;
            // 明細側公式的 {$parent.x}（s4p2 K-05）：事件的來源表頭（逐來源明細時就是列的表頭；逐參照記錄的明細時是要寫入的那筆）
            var lineSide = formula.Side == "line" && lineModule is not null;
            var parsed = FormulaParser.Parse(formula.Expr, side ?? run.SourceModule, lineSide ? run.SourceModule : null);
            if (parsed.Node is null) return (null, $"公式不正確：{parsed.Error}");
            var env = await envs.ForExpressionAsync(formula.Expr, ct);
            if (lineSide) env = env with { Parent = new FormulaParent(run.SourceModule, run.Source) };
            return (FormulaEvaluator.Evaluate(parsed.Node, side ?? run.SourceModule,
                (formula.Side == "line" ? lineValues : run.Source) ?? run.Source, env, to.Config.Scale), null);
        }
        return (constant is { ValueKind: JsonValueKind.String } c && c.GetString() == "today" && to.Type == FieldType.Date
            ? JsonSerializer.SerializeToElement(time.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            : constant, null);
    }

    /// <summary>from 的值：命名結果、$row、經參照讀一層（表頭或明細側）、或來源欄位。asUser 時經參照讀一層照觸發者的權限（I-09）。</summary>
    private async Task<JsonElement?> FromValueAsync(
        EffectRun run, EventFrom from, Module? lineModule, IReadOnlyDictionary<string, JsonElement?>? lineValues, long itemKey, CancellationToken ct,
        bool asUser = false)
    {
        JsonElement? value;
        if (from is { As: { } asRef })
                value = _asResults.TryGetValue((asRef, itemKey), out var asId) || _asResults.TryGetValue((asRef, 0), out asId)
                    ? JsonSerializer.SerializeToElement(asId) : null;   // 前面效果命名的結果（s2g5 C-08）
        else if (from is { Row: true, Side: "header" })
            value = JsonSerializer.SerializeToElement(run.SourceRecordId);   // $self：來源記錄本身的 Id（s3c 設計 §6.5）
        else if (from is { Row: true })
            value = itemKey > 0 ? JsonSerializer.SerializeToElement(itemKey) : null;   // $row：目前列的 Id（s2e §4.10）
        else if (from is { ViaFieldId: { } viaId } && asUser)
            value = from.Side == "line" && lineModule is not null && lineValues is not null
                ? await ViaValueAsUserAsync(lineModule, lineValues, viaId, from.FieldId, ct)
                : await ViaValueAsUserAsync(run.SourceModule, run.Source, viaId, from.FieldId, ct);
        else if (from is { ViaFieldId: { } viaId2 })
            value = (from.Side == "line" && lineModule is not null && lineValues is not null   // s2g5：side line 經 each 列上的參照讀一層
                ? await ViaValuesAsync(lineModule, lineValues, viaId2, ct)
                : await ViaValuesAsync(run.SourceModule, run.Source, viaId2, ct))?.GetValueOrDefault($"f_{from.FieldId}");   // 經參照讀一層（s2e §4.11）
        else
            value = (from.Side == "line" ? lineValues : run.Source)?.GetValueOrDefault($"f_{from.FieldId}");
        return value;
    }

    private readonly Dictionary<(long Field, long Id), IReadOnlyDictionary<string, JsonElement?>?> _viaTargets = new();

    /// <summary>
    /// 經參照讀過的值只在一個效果（含該效果的調和）內沿用：前面的自動動作可能已改掉參照目標（#587）。
    /// 不以每次寫入失效，同一效果逐列建立時指向同一筆的列仍只讀一次。
    /// </summary>
    internal void ForgetViaReads() => _viaTargets.Clear();

    /// <summary>
    /// set[].from.via：來源上的參照欄位指向的記錄的值（系統讀取，不看操作者權限，同 pb1 D-11）。參照空白、目標已刪除或不屬於參照目標模組時 null，
    /// 值留空、由目標欄位的必填檢查擋下（不靜默略過，s2e §4.11）。
    /// </summary>
    private async Task<IReadOnlyDictionary<string, JsonElement?>?> ViaValuesAsync(
        Module owner, IReadOnlyDictionary<string, JsonElement?> ownerValues, long viaFieldId, CancellationToken ct)
    {
        if (ReferenceId(ownerValues.GetValueOrDefault($"f_{viaFieldId}")) is not { } id) return null;
        if (_viaTargets.TryGetValue((viaFieldId, id), out var cached)) return cached;
        return _viaTargets[(viaFieldId, id)] = await ReadViaAsync(modules, records, owner, ownerValues, viaFieldId, ct);
    }

    /// <summary>經參照讀一層的那一筆的值；佔用來源守衛（AllocationSourceInUseStage）算「這一列現在的維度」也用這一段，兩邊取值才一致。</summary>
    internal static async Task<IReadOnlyDictionary<string, JsonElement?>?> ReadViaAsync(IModuleRepository modules, IRecordRepository records,
        Module owner, IReadOnlyDictionary<string, JsonElement?> ownerValues, long viaFieldId, CancellationToken ct)
    {
        if (ReferenceId(ownerValues.GetValueOrDefault($"f_{viaFieldId}")) is not { } id) return null;
        var via = owner.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == viaFieldId);
        return via?.Config.RefTarget is { Kind: ReferenceTarget.ModuleKind } rt && await modules.GetByKeyAsync(rt.Key, includeChildren: false, ct) is { } module
               && await records.GetAsync(id, ct) is { DeleteFlag: false } row && row.ModuleId == module.Id
            ? RecordValueProcessor.Parse(row.ValuesJson) : null;
    }

    /// <summary>
    /// 以觸發者身分經參照讀一層（I-09，用在有 asSystem: false 查表的取值鏈）：來源上的參照欄位觸發者看得到、
    /// 被參照記錄在觸發者的讀取權與資料範圍內、讀的欄位觸發者看得到，才回值；任一不成立當空值（fail closed）。不進系統讀取的快取。
    /// </summary>
    private async Task<JsonElement?> ViaValueAsUserAsync(
        Module owner, IReadOnlyDictionary<string, JsonElement?> ownerValues, long viaFieldId, long fieldId, CancellationToken ct)
    {
        if (ReferenceId(ownerValues.GetValueOrDefault($"f_{viaFieldId}")) is not { } id) return null;
        var via = owner.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == viaFieldId);
        if (via?.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } rt
            || await Disclosure.HiddenFieldsAsync(owner, ct) is not { } ownerHidden || ownerHidden.Contains(via.Id)
            || await modules.GetByKeyAsync(rt.Key, includeChildren: true, ct) is not { } module
            || await records.GetAsync(id, ct) is not { DeleteFlag: false } located || located.ModuleId != module.Id
            // 值只採範圍判斷那一次查詢讀到的（#539）；第一次讀取只用來定位
            || await Disclosure.SeenAsync(module, located, ct) is not { } seen
            || module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId && f.Status == FieldStatus.Active) is not { } field
            || !seen.Get(field).TryGet(out var value))
            return null;
        return value;
    }

    /// <summary>參照欄位的值 → 記錄 Id；空白或格式不對回 null。</summary>
    internal static long? ReferenceId(JsonElement? value) =>
        value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } v
        && Domain.FieldTypes.Handlers.ReferenceHandler.KeyOf(v) is { } key
        && long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    // ---- update ----

    private async Task<ServiceResult?> UpdateAsync(EffectRun run, EventEffect fx, CancellationToken ct)
    {
        if (fx.Via is not { } via || !run.Source.TryGetValue($"f_{via}", out var reference) || reference is not { ValueKind: not JsonValueKind.Null })
            return null;   // 參照為空：略過，不算錯誤
        var idText = reference.Value.ValueKind == JsonValueKind.Number ? reference.Value.GetRawText() : reference.Value.GetString();
        if (!long.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetId)) return null;

        var target = await modules.GetByKeyAsync(fx.TargetModuleKey!, includeChildren: true, ct);
        if (target is null || !target.IsWritable()) return ServiceResult.Conflict($"目標模組「{fx.TargetModuleKey}」未啟用或已關閉", RuleErrorCodes.EffectTargetUnavailable);
        var (values, error) = await BuildValuesAsync(run, fx, target, null, null, ct);
        if (error is not null) return ServiceResult.Conflict(error);
        var requiredMissing = new HashSet<string>();
        var updated = await writer.UpdateAsync(targetId, values, ct, requiredMissing);
        if (updated.IsSuccess) return null;
        // 取值鏈或查表全空被必填擋下：和 create 同一個 409（設計 §10.2）；經 via 讀空的 update 維持原行為
        var chainEmpty = ViaEmptyKeys(fx.Set, target, values, includeVia: false);
        return updated is { IsInvalid: true } && updated.Errors.Count > 0
            && updated.Errors.Keys.All(k => chainEmpty.Contains(k) && requiredMissing.Contains(k))
            ? await EmptyRequiredAsync(run, fx.Set, target, targetId, updated, ct)
            : updated;
    }

    // ---- reverse ----

    private async Task<ServiceResult?> ReverseAsync(EffectRun run, EventEffect fx, CancellationToken ct)
    {
        var target = await modules.GetByKeyAsync(fx.TargetModuleKey!, includeChildren: true, ct);
        if (target is null || !target.IsWritable()) return ServiceResult.Conflict($"目標模組「{fx.TargetModuleKey}」未啟用或已關閉", RuleErrorCodes.EffectTargetUnavailable);
        var ledger = await ledgers.GetByModuleAsync(target.Id, ct);
        // 非流水帳（s3c K-01）：只收沖「含明細樣板的新增效果」，沖銷＝刪除表頭（明細跟著刪）；其餘仍拒絕（fail closed）
        var linesReversal = ledger is null
            && (await events.GetByKeyAsync(fx.OfEvent ?? "", ct))?.Definition.Effects.FirstOrDefault(x => x.Code == fx.OfEffect)?.Lines is { Count: > 0 };
        if (ledger is null && !linesReversal) return ServiceResult.Conflict($"模組「{target.Key}」不是流水帳，無法沖銷");

        // ofRecord（s2e §4.6）：改查這筆記錄所沖銷的原記錄（R1）的事實；欄位空白就不沖、不報錯。新事實仍記在本記錄，ItemKey 是被沖的原目標
        var ofSource = run.SourceRecordId;
        if (fx.OfRecordFieldId is { } ofRecordField)
        {
            if (ReferenceId(run.Source.GetValueOrDefault($"f_{ofRecordField}")) is not { } original) return null;
            ofSource = original;
        }
        if (ledger is null) return await DeleteCreatedAsync(run, fx, ofSource, ct);
        var created = await facts.ListByEffectAsync(fx.OfEvent!, fx.OfEffect!, ofSource, ct);
        foreach (var fact in created)
        {
            if (await facts.FindAsync(run.Event.Key, fx.Code, run.SourceRecordId, fact.TargetRecordId, ct) is not null) continue;
            var original = await records.GetAsync(fact.TargetRecordId, ct);
            if (original is null || await ledgers.FindReversalOfAsync(original.Id, ct) is not null) continue;   // 已沖銷過就略過

            var plan = await reverser.PlanAsync(target, ledger, original, null, null, ct);
            if (plan.Failed) return plan.Conflict is not null ? ServiceResult.Conflict(plan.Conflict) : ServiceResult.Invalid(plan.Errors);
            var reversed = await writer.CreateAsync(run.OwnerUserId, target.Key, plan.Values, plan.Details.Count > 0 ? plan.Details : null, ct, mirrors: true);
            if (!reversed.IsSuccess) return reversed;
            var reversalId = ((RecordService.Data.DynamicRecordResponse)reversed.Data!).Id;
            ledgers.AddReversal(new LedgerReversal { OriginalRecordId = original.Id, ReversalRecordId = reversalId, CreatedTime = time.Now });
            AddFact(run, fx, original.Id, reversalId);
            await CommitFactsAsync(ct);
        }
        return null;
    }

    // ---- custom ----

    private async Task<ServiceResult?> CustomAsync(EffectRun run, EventEffect fx, CancellationToken ct)
    {
        var handler = handlers.Find(fx.Handler);
        if (handler is null) return ServiceResult.Conflict($"找不到外掛處理器「{fx.Handler}」", RuleErrorCodes.EffectHandlerMissing);
        var context = new EffectContext(run.SourceModule.Key, run.SourceRecordId, run.Source, fx.Args, operation.OperationId, run.Depth,
            writer.Restrict(handler.DeclareWrites(fx.Args), run.OwnerUserId));
        var result = await handler.ApplyAsync(context, ct);
        return result.Error is null ? null : ServiceResult.Conflict(result.Error);
    }

    // ---- facts ----

    private void AddFact(EffectRun run, EventEffect fx, long itemKey, long targetRecordId) =>
        facts.Add(new EventFact
        {
            EventKey = run.Event.Key, EffectCode = fx.Code, SourceRecordId = run.SourceRecordId, ItemKey = itemKey,
            TargetRecordId = targetRecordId, OperationId = operation.OperationId, CreatedTime = time.Now,
            LocksSource = fx.FactLocksSource   // K-10：記下寫入當時的設定，之後改效果不影響這筆
        });

    private async Task CommitFactsAsync(CancellationToken ct)
    {
        try
        {
            await uow.CommitAsync(ct);
        }
        catch (DbUpdateException e) when (errors.IsUniqueViolation(e))
        {
            throw new InvalidOperationException("自動動作的記帳紀錄重複（同一個自動動作對同一筆來源已經產生過連動記錄）", e);
        }
    }
}
