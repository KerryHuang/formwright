using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.PeriodLockService;

/// <summary>
/// 期間鎖定的完整性守衛（s3b 設計 §4.8，可寫死清單第 4、8 點）：被鎖定組引用的依據欄位不能刪除、停用、改型別；成員模組不能改成明細模組。
/// 訊息指出是哪個鎖定組引用（第一個）。
/// </summary>
public sealed class PeriodLockDesignGuard(PeriodLockIndex index)
{
    /// <summary>欄位是某個鎖定組的依據欄位時回訊息（<paramref name="key"/> 是刪除、停用、改型別三種訊息鍵之一）。</summary>
    public async Task<MessageRef?> DateFieldInUseAsync(IReadOnlyCollection<long> fieldIds, string key, CancellationToken ct)
    {
        var s = await index.SnapshotAsync(ct);
        var member = s.Members.Where(m => fieldIds.Contains(m.DateFieldId)).OrderBy(m => m.GroupId).FirstOrDefault();
        return member is null ? null : PeriodLockMessages.FieldGuard(key, s.Groups.First(g => g.Id == member.GroupId));
    }

    /// <summary>模組是鎖定組成員時，不能加上明細關係變成明細模組。</summary>
    public async Task<MessageRef?> BecomesDetailAsync(Module module, CancellationToken ct) =>
        (await index.MembershipsAsync(module.Id, ct)) is { Count: > 0 } list
            ? MessageRef.Of(MessageText.PeriodLockMemberBecomesDetail, list[0].Group.NameI18n) : null;
}
