using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>
/// 整批重算（s2e 設計 §4.4「目標擁有者關閉時」「來源列的增刪」）：對指定模組的每一列重算全部履約欄位並寫回差異，只寫回、不檢查上下限。
/// 模組不可寫（擁有者關閉中）時略過，由重開時的整批重算處理。依賴失效的目標模組不寫回、其他模組照常，回第一個失效原因（重開時整個回 409 回滾；刪除積木包回警告、調和寫 log）。
/// </summary>
public sealed class TraceTotalRecompute(
    ITraceTotalRepository repo, IModuleRepository modules, IRecordRepository records, TraceTotalCalculator calculator,
    TraceTotalStage stage, IUnitOfWork uow, WorkflowService.Auto.AutoTransitionExecutor autoTransitions, IWriteJournal journal,
    CheckService.CheckStage checks, IOperationContext operation)
{
    /// <param name="cause">
    /// 重算後自動轉移的歷程來由（s2e §4.9）：重開是 appReopen，其他（升級、刪除積木包、卸除）是 recompute。
    /// 自動轉移失敗（寫入失敗、簽核中、寫入後檢查違規）丟 <see cref="WorkflowService.Auto.AutoTransitionFailedException"/>，不轉成回傳值。
    /// </param>
    public async Task<MessageRef?> RecomputeModulesAsync(IEnumerable<long> moduleIds, CancellationToken ct, string cause = HistoryCauses.Recompute)
    {
        var lineModules = new List<(Module Module, List<Record> Live)>();
        await uow.CommitAsync(ct);
        var all = await repo.ListSourcesAsync(ct);
        MessageRef? firstBroken = null;
        foreach (var moduleId in moduleIds.Distinct().Order())
        {
            if (await modules.GetByIdAsync(moduleId, includeChildren: true, ct) is not { } module || !module.IsWritable()) continue;
            var fields = TraceTotalSnapshot.TraceFields(module);
            if (fields.Count == 0) continue;
            var sources = new List<TraceSource>();
            MessageRef? broken = null;
            foreach (var row in all.Where(s => s.TargetModuleId == moduleId))
            {
                var (source, reason) = await calculator.ResolveAsync(row, ct);
                if (source is null) { broken ??= reason; continue; }
                sources.Add(source);
            }
            // 依賴失效的目標模組整個不寫回（只用部分來源會寫出錯的值），其他模組照常重算；回第一個失效原因給呼叫端（審查建議 2）
            if (broken is not null) { firstBroken ??= broken; continue; }
            var live = (await records.ListAllByModuleAsync(moduleId, ct)).Where(r => !r.DeleteFlag).ToList();
            if (live.Count == 0) continue;
            lineModules.Add((module, live));
            var ids = live.Select(r => r.Id).ToList();
            var baselines = (await repo.ListBaselinesAsync(ids, fields.Select(f => f.Id).ToList(), ct))
                .ToDictionary(b => (b.RecordId, b.FieldId), b => b.Qty);
            var sums = new Dictionary<long, Dictionary<long, decimal>>();
            foreach (var s in sources) sums[s.Row.Id] = (await calculator.SumsAsync(s, ids, null, ct)).After;
            foreach (var record in live)
            {
                var rows = fields.Select(f =>
                {
                    var mine = sources.Where(s => s.Row.TargetFieldId == f.Id).ToDictionary(s => s.Row.Id, s => sums[s.Row.Id][record.Id]);
                    var b = baselines.GetValueOrDefault((record.Id, f.Id));
                    return new TraceTotalRow(record.Id, module, f, b, b, mine, mine, false);
                }).ToList();
                await stage.WriteBackAsync(record, module, rows, RecordValueProcessor.Parse(record.ValuesJson), ct);
            }
        }
        await uow.CommitAsync(ct);
        await AutoTransitionsAsync(lineModules, cause, ct);
        return firstBroken;
    }

    /// <summary>
    /// 管線外的自動轉移（s2e §4.9「管線外的整批重算」「管線外的狀態後檢查」，複審 R2、複審 2 R2-a／R2-b）：被重算列所屬、
    /// 宣告了自動轉移的表頭各評估一次，經共用執行器寫入；本批全部寫完並 flush 之後，以本批的轉移前後值統一跑一次檢查。
    /// 違規或評估失敗算自動轉移失敗，丟例外讓外層整筆 409 回滾。
    /// </summary>
    private async Task AutoTransitionsAsync(List<(Module Module, List<Record> Live)> lineModules, string cause, CancellationToken ct)
    {
        var headers = new SortedDictionary<long, Module>();
        foreach (var (lineModule, live) in lineModules)
        {
            // 表頭條件（s3c K-05）：被重算的記錄本身有表頭條件的自動轉移（表頭的履約欄位，K-04）
            if (lineModule.Workflow?.AutoTransitions.Any(t => t.Auto!.OnHeader) == true)
                foreach (var record in live) headers.TryAdd(record.Id, lineModule);
            if (ModuleRelations.DetailFieldOf(lineModule) is not { Config.RefTarget.Key: { } headerKey } parent
                || await modules.GetByKeyAsync(headerKey, includeChildren: true, ct) is not { Workflow: { } wf } header
                || !wf.AutoTransitions.Any(t => t.Auto!.LinesModuleId == lineModule.Id)) continue;
            foreach (var line in live)
                if (ConversionService.ConversionLedger.NumberOf(RecordValueProcessor.Parse(line.ValuesJson), parent.Key) is { } id)
                    headers.TryAdd((long)id, header);
        }
        if (headers.Count == 0) return;
        var mark = journal.Entries.Count == 0 ? 0 : journal.Entries.Max(e => e.Seq);
        var written = new HashSet<long>();
        var info = new RecordService.HistoryCauseInfo(cause, operation.OperationId, null);
        foreach (var (headerId, header) in headers)
            if (await autoTransitions.ApplyAsync(header, headerId, WorkflowService.Auto.AutoTransitionExecutor.Saved, info, ct) is { } w)
                written.Add(w.RecordId);
        if (written.Count == 0) return;
        await uow.CommitAsync(ct);
        // 批次範圍內（跨整合的升級、重開、刪除積木包）只累積，整個請求寫完才由 Batch.CompleteAsync 檢查一次（複審 R9）
        if (_batchDepth > 0) { _batchWritten.UnionWith(written); return; }
        await CheckAsync(mark, written, ct);
    }

    /// <summary>以 <paramref name="mark"/> 之後、<paramref name="written"/> 這些表頭的轉移前後值統一跑一次檢查；違規或評估失敗丟自動轉移失敗。</summary>
    private async Task CheckAsync(long mark, IReadOnlySet<long> written, CancellationToken ct)
    {
        if (written.Count == 0) return;
        await uow.CommitAsync(ct);
        var batch = JournalView.Merge(journal.Entries.Where(e => e.Seq > mark && written.Contains(e.RecordId)));
        if (await checks.EvaluateAsync(batch, ct) is { } failure)
            throw new WorkflowService.Auto.AutoTransitionFailedException(failure.IsConflict ? failure
                : ServiceResult.Conflict(MessageRef.Literal(string.Join("；", failure.Errors.Values.SelectMany(v => v)))));
    }

    private int _batchDepth;
    private long _batchMark;
    private readonly HashSet<long> _batchWritten = [];

    /// <summary>
    /// 開一個批次範圍（s2e §4.9「整批完成後統一跑」，複審 R9）：範圍內多次整批重算的自動轉移照常寫入，但寫入後檢查延到最外層
    /// <see cref="Batch.CompleteAsync"/> 一次跑，以整批第一筆前值與最後一筆後值判斷；可巢狀，只有最外層會檢查。
    /// 沒有 Complete 就離開（例外）時只關閉範圍、不檢查，交外層整筆回滾。
    /// </summary>
    public Batch BeginBatch()
    {
        if (_batchDepth++ == 0)
        {
            _batchMark = journal.Entries.Count == 0 ? 0 : journal.Entries.Max(e => e.Seq);
            _batchWritten.Clear();
        }
        return new Batch(this);
    }

    public sealed class Batch(TraceTotalRecompute owner) : IDisposable
    {
        private bool _closed;

        /// <summary>關閉範圍；是最外層時以整批的轉移跑一次檢查。</summary>
        public async Task CompleteAsync(CancellationToken ct)
        {
            if (_closed) return;
            _closed = true;
            if (--owner._batchDepth > 0) return;
            var written = owner._batchWritten.ToHashSet();
            owner._batchWritten.Clear();
            await owner.CheckAsync(owner._batchMark, written, ct);
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            if (--owner._batchDepth == 0) owner._batchWritten.Clear();
        }
    }

    /// <summary>某些來源列所屬的目標模組（來源列增刪後要重算的範圍）。</summary>
    public static IEnumerable<long> TargetsOf(IEnumerable<TraceTotalSource> sources) => sources.Select(s => s.TargetModuleId).Distinct();
}
