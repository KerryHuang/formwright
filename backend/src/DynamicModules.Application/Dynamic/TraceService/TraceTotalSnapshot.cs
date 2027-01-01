using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>一個被追溯列的一個履約欄位：基準量與各來源（依來源列 Id）合計的寫入前、後值。</summary>
public sealed record TraceTotalRow(
    long RowId, Module Module, Field Field, decimal BaseBefore, decimal BaseAfter,
    IReadOnlyDictionary<long, decimal> SumsBefore, IReadOnlyDictionary<long, decimal> SumsAfter, bool HasInput)
{
    public decimal Before => BaseBefore + SumsBefore.Values.Sum();
    public decimal After => BaseAfter + SumsAfter.Values.Sum();
}

/// <summary>快照結果：受影響列的前後值；Failure 是人工輸入不合法或依賴失效（整筆回錯）。</summary>
public sealed record TraceTotalView(IReadOnlyList<TraceTotalRow> Rows, IReadOnlyList<TraceSource> Sources, ServiceResult? Failure)
{
    public static readonly TraceTotalView Empty = new([], [], null);
}

/// <summary>
/// 請求範圍的履約快照（s2e 設計 §4.4「人工輸入的寫入路徑」第 4、5 點、「判斷用的快照」）：第一次被呼叫時依寫入日誌與
/// <see cref="TraceTotalInputs"/> 算出受影響列的基準量與來源合計前後值並快取，同一請求內再呼叫回同一份。
/// <see cref="TraceTotalStage"/> 與轉換數量階段都向它取值，不讀對方寫出的結果，兩者誰先跑結果相同。
/// </summary>
public sealed class TraceTotalSnapshot(
    IWriteJournal journal, IUnitOfWork uow, ITraceTotalRepository repo, IModuleRepository modules,
    TraceTotalCalculator calculator, TraceTotalInputs inputs, TraceTotalActivity activity, IRecordGate gate)
{
    private TraceTotalView? _view;
    private int _generation = -1;

    public async Task<TraceTotalView> GetAsync(CancellationToken ct)
    {
        if (_view is not null && _generation == journal.Generation) return _view;
        _generation = journal.Generation;
        return _view = await ComputeAsync(ct);
    }

    private async Task<TraceTotalView> ComputeAsync(CancellationToken ct)
    {
        await uow.CommitAsync(ct);   // 先把本次請求的變更刷進資料庫，來源查詢才看得到（比照轉換數量階段）
        var merged = JournalView.Merge(journal.Entries).ToDictionary(e => e.RecordId);
        var typed = inputs.Items.Where(i => i.Record.Id != 0).ToList();
        var all = await repo.ListSourcesAsync(ct);
        if (merged.Count == 0 && typed.Count == 0) return TraceTotalView.Empty;
        // 適用條件看這一列寫入後的值（s2e §4.12）
        IReadOnlyDictionary<string, JsonElement?> RowValues(Record record) =>
            merged.TryGetValue(record.Id, out var entry) ? TraceTotalCalculator.AfterOf(entry).Values : RecordValueProcessor.Parse(record.ValuesJson);
        List<TraceTotalSource>? active = null;
        // 人工輸入而操作者判斷不了條件（vg1 設計 §7.4）：不論條件成不成立都擋。全部輸入先看完才開始算，
        // 免得看得到的那一列先回出合計或鎖定的錯誤，結果隨列的順序改變
        foreach (var input in typed.Where(i => !i.BySystem))
        {
            if (await modules.GetByIdAsync(input.Record.ModuleId, includeChildren: true, ct) is not { } module
                || TraceFields(module).FirstOrDefault(f => f.Id == input.FieldId) is not { Config.TraceTotal.AllowsBaseline: true } field) continue;
            active ??= await activity.ActiveSourcesAsync(all, ct);
            if (!await activity.CanJudgeAsync(module, field, active, input.CanSee, RowValues(input.Record), ct))
                return new TraceTotalView([], [], HiddenReason.Conflict());
        }

        // 候選模組：來源、狀態或目標模組被本次寫入碰到的目標模組、有人工輸入的模組、本次寫入碰到而且有履約欄位的模組
        // （都沒碰到的目標模組不會重算到，不解析它的來源：§4.4「沒碰到只多一次查詢」，審查建議 3）
        var touched = merged.Values.Select(e => e.ModuleId).ToHashSet();
        var moduleIds = all.Where(s => touched.Contains(s.SourceModuleId) || touched.Contains(s.StateModuleId) || touched.Contains(s.TargetModuleId))
            .Select(s => s.TargetModuleId).Concat(typed.Select(i => i.Record.ModuleId)).ToHashSet();
        foreach (var id in merged.Values.Select(e => e.ModuleId).Distinct())
            if (!moduleIds.Contains(id) && await modules.GetByIdAsync(id, includeChildren: true, ct) is { } m && TraceFields(m).Count > 0)
                moduleIds.Add(id);
        if (moduleIds.Count == 0) return TraceTotalView.Empty;

        var rows = new List<TraceTotalRow>();
        var used = new List<TraceSource>();
        foreach (var moduleId in moduleIds.Order())
        {
            if (await modules.GetByIdAsync(moduleId, includeChildren: true, ct) is not { } module) continue;
            var fields = TraceFields(module);
            if (fields.Count == 0) continue;
            var affected = merged.Values.Where(e => e.ModuleId == moduleId).Select(e => e.RecordId).ToHashSet();
            affected.UnionWith(typed.Where(i => i.Record.ModuleId == moduleId).Select(i => i.Record.Id));
            var sources = new List<TraceSource>();
            TraceBroken? broken = null;
            foreach (var row in all.Where(s => s.TargetModuleId == moduleId))
            {
                var (source, reason) = await calculator.ResolveAsync(row, ct);
                if (source is null)
                {
                    // 讀不到依賴：本次寫入碰到它的來源或狀態模組，或碰到目標模組，才算「會重算到」
                    if (merged.Values.Any(e => e.ModuleId == row.SourceModuleId || e.ModuleId == row.StateModuleId) || affected.Count > 0)
                        broken ??= reason;
                    continue;
                }
                if (fields.All(f => f.Id != row.TargetFieldId))
                {
                    if (merged.Values.Any(e => e.ModuleId == row.SourceModuleId || e.ModuleId == row.StateModuleId) || affected.Count > 0)
                        broken ??= TraceBroken.Missing;
                    continue;
                }
                sources.Add(source);
                affected.UnionWith(await calculator.AffectedRowsAsync(source, merged, ct));
            }
            if (broken is not null) return new TraceTotalView([], [], await TraceTotalMessages.DependencyBrokenAsync(broken, gate, ct));
            if (affected.Count == 0) continue;
            used.AddRange(sources);

            var ids = affected.Order().ToList();
            var baselines = (await repo.ListBaselinesAsync(ids, fields.Select(f => f.Id).ToList(), ct))
                .ToDictionary(b => (b.RecordId, b.FieldId), b => b.Qty);
            var sums = new Dictionary<long, (Dictionary<long, decimal> Before, Dictionary<long, decimal> After)>();
            foreach (var s in sources) sums[s.Row.Id] = await calculator.SumsAsync(s, ids, merged, ct);

            foreach (var id in ids)
                foreach (var field in fields)
                {
                    var mine = sources.Where(s => s.Row.TargetFieldId == field.Id).ToList();
                    var sumsBefore = mine.ToDictionary(s => s.Row.Id, s => sums[s.Row.Id].Before[id]);
                    var sumsAfter = mine.ToDictionary(s => s.Row.Id, s => sums[s.Row.Id].After[id]);
                    var baseBefore = baselines.GetValueOrDefault((id, field.Id));
                    var baseAfter = baseBefore;
                    var input = typed.LastOrDefault(i => i.Record.Id == id && i.FieldId == field.Id);
                    var hasInput = input is not null;
                    if (input is not null)
                    {
                        if (!field.Config.TraceTotal!.AllowsBaseline)
                            return new TraceTotalView([], [], ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, TraceTotalMessages.NotManual(await LabelAsync(module, input.Record, field, ct))));
                        active ??= await activity.ActiveSourcesAsync(all, ct);
                        // 判斷用的欄位失效 → 409（不當不符合：那是放寬）
                        switch (await activity.LockedAsync(module, field, active, RowValues(input.Record), ct))
                        {
                            case null: return new TraceTotalView([], [], await TraceTotalMessages.DependencyBrokenAsync(TraceBroken.Missing, gate, ct));
                            case true: return new TraceTotalView([], [], ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, TraceTotalMessages.Locked(await LabelAsync(module, input.Record, field, ct))));
                        }
                        var sourcesAfter = sumsAfter.Values.Sum();
                        baseAfter = input.Value - sourcesAfter;
                        if (baseAfter < 0)
                        {
                            var shown = (await gate.SeeForMessageAsync(module, input.Record, ct))?.Disclose(sourcesAfter, field) ?? default;
                            return new TraceTotalView([], [], ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, TraceTotalMessages.BelowSources(field, shown)));
                        }
                    }
                    rows.Add(new TraceTotalRow(id, module, field, baseBefore, baseAfter, sumsBefore, sumsAfter, hasInput));
                }
        }
        return new TraceTotalView(rows, used, null);
    }

    /// <summary>被擋的輸入可能是系統填的：操作者看不到那個欄位就不說名稱（#637）。</summary>
    private async Task<object> LabelAsync(Module module, Record record, Field field, CancellationToken ct) =>
        (await gate.SeeForMessageAsync(module, record, ct))?.CanSee(field) == true ? field.LabelI18n : MessageRef.Of(MessageText.HiddenFieldName);

    /// <summary>
    /// 指定列某個履約欄位的交易後值（s2e 設計 §4.9「取值」，V-B2）：受影響的列用快照，本次沒受影響（但同一張表頭）的列由來源事實重算，
    /// 不讀保存值。來源依賴失效回 null（呼叫端不動狀態；寫入的失效已由履約階段擋下）。
    /// </summary>
    public async Task<Dictionary<long, decimal>?> AfterForRowsAsync(Field field, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var view = await GetAsync(ct);
        var result = view.Rows.Where(r => r.Field.Id == field.Id && ids.Contains(r.RowId)).ToDictionary(r => r.RowId, r => r.After);
        var rest = ids.Where(id => !result.ContainsKey(id)).Distinct().Order().ToList();
        if (rest.Count == 0) return result;
        var merged = JournalView.Merge(journal.Entries).ToDictionary(e => e.RecordId);
        var baselines = (await repo.ListBaselinesAsync(rest, [field.Id], ct)).ToDictionary(b => b.RecordId, b => b.Qty);
        foreach (var id in rest) result[id] = baselines.GetValueOrDefault(id);
        foreach (var row in (await repo.ListSourcesAsync(ct)).Where(s => s.TargetFieldId == field.Id))
        {
            var (source, _) = await calculator.ResolveAsync(row, ct);
            if (source is null) return null;
            foreach (var (id, sum) in (await calculator.SumsAsync(source, rest, merged, ct)).After) result[id] += sum;
        }
        return result;
    }

    /// <summary>模組裡啟用中的履約欄位。</summary>
    public static List<Field> TraceFields(Module m) =>
        m.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active && f.Config.TraceTotal is not null).ToList();
}
