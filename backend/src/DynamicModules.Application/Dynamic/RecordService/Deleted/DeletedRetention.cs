using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;

namespace DynamicModules.Application.Dynamic.RecordService.Deleted;

/// <summary>
/// 已刪除記錄的保留期（階段 5 設計 §8.4）：到期日平常以批次所屬模組的政策現算，改了保留天數立即適用；模組已被刪除的批次以存下的
/// <see cref="RecordDeleteBatch.PurgeDueUtc"/> 為準（D-29）。清單、還原與排程清理共用這一份，不會一邊說能還原、一邊已經清掉。
/// </summary>
public sealed class DeletedRetention(IPolicyReader policies, TimeProvider clock)
{
    public DateTime NowUtc => clock.GetUtcNow().UtcDateTime;

    public Task<int> DaysAsync(long moduleId, CancellationToken ct) => policies.IntAsync(PolicyCatalog.RecordDeletedRetentionDays, moduleId, ct);

    public async Task<DateTime> DueAsync(RecordDeleteBatch batch, CancellationToken ct) =>
        batch.PurgeDueUtc ?? batch.DeletedUtc.AddDays(await DaysAsync(batch.ModuleId, ct));

    public async Task<bool> ExpiredAsync(RecordDeleteBatch batch, CancellationToken ct) => await DueAsync(batch, ct) <= NowUtc;

    /// <summary>剩幾天，不足一天算一天。</summary>
    public int DaysLeft(DateTime dueUtc) => Math.Max(0, (int)Math.Ceiling((dueUtc - NowUtc).TotalDays));
}
