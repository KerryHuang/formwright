using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AttachmentService;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.DeleteService;

/// <summary>
/// 實際清除並移除一個模組，附事後條件（模組刪除後不可殘留記錄列，否則丟例外讓外層交易回滾）。
/// 模組層級的刪除與應用程式層級的刪除共用這一份，兩邊的判斷條件才會是同一份程式。
/// </summary>
public class ModuleRemover(
    IModuleRepository modules, IRecordRepository records, IDeletionRepository deletion, IConversionRepository conversions,
    IEventRepository events, ICheckRepository checks, ILedgerRepository ledgers, ITaskRepository tasks, IAttachmentStore store,
    AfterCommitActions afterCommit, IUnitOfWork uow, ITaskRuleRepository taskRules, OpsService.RulePause.RulePauseCleanup rulePause,
    ITraceTotalRepository traceTotals, IRecordPurgeRepository recordPurge, RecordService.Deleted.DeletedRetention retention)
{
    /// <summary>清除與移除包在清除許可內（權限軸設計 §7.4）；結束後由 repository 確認模組已不存在。</summary>
    public Task RemoveAsync(long moduleId, CancellationToken ct) =>
        deletion.RunCleanupAsync(CleanupTarget.Module(moduleId), () => RemoveInCleanupAsync(moduleId, ct), ct);

    private async Task RemoveInCleanupAsync(long moduleId, CancellationToken ct)
    {
        var module = (await modules.GetByIdAsync(moduleId, includeChildren: true, ct))!;
        var taskFiles = await tasks.ListAttachmentKeysByModuleAsync(moduleId, ct);
        // 規則的健康列沒有外鍵，在規則隨模組清除之前一起刪，暫停事件結案（維運設計 §17.2.7）
        await rulePause.RulesDeletedAsync((await taskRules.ListByModuleAsync(moduleId, ct)).Select(r => r.Id).ToList(), ct);
        // 根記錄在這個模組的刪除批次留到原本的到期日，別的模組的連帶成員才清得掉；保留天數的覆寫會跟著模組刪除，先算好存下來（D-29）
        await recordPurge.SetPurgeDueAsync(moduleId, await retention.DaysAsync(moduleId, ct), ct);
        await deletion.PurgeModuleAsync(moduleId, ct);
        // 轉換定義對來源、目標模組的外鍵是 Restrict；走到這裡代表盤點已確認沒有應用程式外的引用，定義一起移除
        foreach (var c in await conversions.ListTouchingAsync(moduleId, ct))
            conversions.Remove(c);
        // 事件、檢查、分錄設定同樣是 Restrict 外鍵；盤點已確認引用都在這次一起刪除的集合內
        foreach (var e in await events.ListAsync(ct))
            if (EffectReferences.Of(e, (await modules.GetByIdAsync(e.SourceModuleId, includeChildren: false, ct))?.Key ?? "").ModuleKeys.Contains(module.Key))
                events.Remove((await events.GetByKeyAsync(e.Key, ct))!);
        foreach (var c in await checks.ListByModuleAsync(moduleId, ct)) checks.Remove((await checks.GetByKeyAsync(c.Key, ct))!);
        if (await ledgers.GetByModuleAsync(moduleId, ct) is { } ledger) ledgers.Remove(ledger);
        // 履約來源與基準量沒有外鍵（s2e §4.4「來源列的增刪」）：模組是目標、來源或狀態判斷所在時一起刪，欄位的基準量一起清
        var fieldIds = module.Blocks.SelectMany(b => b.Fields).Select(f => f.Id).ToList();
        foreach (var source in await traceTotals.ListSourcesTouchingAsync(fieldIds, [moduleId], ct)) traceTotals.RemoveSource(source);
        await traceTotals.RemoveBaselinesOfFieldsAsync(fieldIds, ct);
        modules.Remove(module);
        await uow.CommitAsync(ct);
        // 事後條件：讀已提交的資料庫上，檢查與清除之間可能有人寫入
        if (await records.AnyByModuleAsync(moduleId, ct))
            throw new InvalidOperationException("刪除模組後仍有記錄，已回滾");
        // 任務留言附件的檔案：等最外層交易提交後才刪（DeleteApp 後面的模組失敗回滾時檔案還在）；單檔失敗只記 log，留給清掃
        foreach (var key in taskFiles) afterCommit.Add($"刪除任務留言附件 {key}", () => store.Delete(key));
    }
}
