using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.PeriodLocks;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PeriodLockService;

public sealed record PeriodLockMemberDto(
    string Module, I18nText ModuleName, string DateField, I18nText DateFieldLabel, bool DateFieldRequired, IReadOnlyList<long> OpenStates);

public sealed record PeriodLockHistoryDto(string Action, DateOnly? From, DateOnly? To, string? Reason, string UserId, DateTime Time);

public sealed record PeriodLockGroupDto(
    string Code, I18nText Name, DateOnly? LockedThrough, bool AllowOpenRecords, bool FromApp, string RowVersion,
    IReadOnlyList<PeriodLockMemberDto> Members, IReadOnlyList<long> LockGroups, IReadOnlyList<long> UnlockGroups,
    bool CanLock, bool CanUnlock, DateOnly DefaultLockDate, IReadOnlyList<PeriodLockHistoryDto> RecentHistory);

/// <summary>期間鎖定頁的資料：<see cref="CanDefine"/> 是系統管理員（可改定義），<see cref="Today"/> 是營運時區的今天（鎖定日上限）。</summary>
public sealed record PeriodLockListResponse(IReadOnlyList<PeriodLockGroupDto> Groups, bool CanDefine, DateOnly Today, int MaxGroups);

/// <summary>一個成員在某段期間的筆數：落在期間的、其中未完成的（狀態在未完成狀態內或有進行中簽核）。</summary>
public sealed record PeriodLockCountRow(string Module, I18nText ModuleName, int Records, int Open);

/// <summary>
/// 鎖前檢查與改定義的影響。<see cref="From"/>（不含）到 <see cref="To"/>（含）；<see cref="Blocked"/> 為真表示有未完成的記錄、鎖定組又不允許。
/// </summary>
public sealed record PeriodLockPreviewResponse(DateOnly? From, DateOnly? To, IReadOnlyList<PeriodLockCountRow> Members, int OpenTotal, bool Blocked);

public sealed record PeriodLockHistoryPage(IReadOnlyList<PeriodLockHistoryDto> Items, int Total);

/// <summary>模組 schema 回應裡的鎖定提示（§11）：表單依此即時提示，鍵是依據欄位。</summary>
public sealed record PeriodLockSchemaDto(string Code, I18nText Name, string DateField, DateOnly LockedThrough);

/// <summary>記錄讀取回應裡的鎖定狀態（§11）：第一個成立的鎖定組；明細記錄看表頭時 <see cref="Header"/> 為真。</summary>
public sealed record PeriodLockRecordDto(string Code, I18nText Name, DateOnly LockedThrough, bool Header);

public static class PeriodLockMapping
{
    public static PeriodLockHistoryDto ToDto(this PeriodLockHistory h) => new(h.Action, h.FromDate, h.ToDate, h.Reason, h.UserId, h.CreatedTime);
}

/// <summary>
/// 數一個成員落在 (from, to] 的記錄與其中未完成的筆數（§4.6 第 2 點）。讀模組內未刪除記錄的值（不追蹤），依據欄位在記憶體判斷；
/// 小型企業每月單據量在千筆級，第一版不另建索引查詢。
/// </summary>
public sealed class PeriodLockCounter(IRecordRepository records, IApprovalInstanceRepository instances, PeriodLockIndex index)
{
    public async Task<(int Records, int Open)> CountAsync(
        Module module, Field dateField, IReadOnlyCollection<long> openStates, DateOnly? from, DateOnly to, CancellationToken ct)
    {
        var pending = (await instances.ListPendingByModulesAsync([module.Id], ct)).Select(p => p.RecordId).ToHashSet();
        var (count, open) = (0, 0);
        foreach (var row in await records.ListLiveValuesAsync(module.Id, ct))
        {
            var values = RecordValueProcessor.Parse(row.ValuesJson);
            if (PeriodLockRules.DateOf(dateField, values, index.BusinessOffset) is not { } date || date > to || (from is { } f && date <= f)) continue;
            count++;
            if (pending.Contains(row.Id) || (module.Workflow?.StateOf(values) is { } state && openStates.Contains(state))) open++;
        }
        return (count, open);
    }
}
