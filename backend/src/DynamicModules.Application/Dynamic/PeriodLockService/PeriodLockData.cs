using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Dynamic.EventService;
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

/// <summary>
/// 一個成員在某段期間的筆數：落在期間的、其中未完成的（狀態在未完成狀態內或有進行中簽核）。筆數只透露呼叫者看得到的（審查必修 1）：
/// 沒有讀取權或依據欄位對他隱藏時 <see cref="Records"/>、<see cref="Open"/> 是 null，只回 <see cref="HasRecords"/>、<see cref="HasOpen"/>；
/// 只有工作流程狀態欄位對他隱藏時 <see cref="Open"/> 是 null；
/// 資料範圍受限時 <see cref="Scoped"/> 為真，筆數只算範圍內的。<see cref="HasRecords"/>、<see cref="HasOpen"/> 以全部記錄判斷。
/// </summary>
public sealed record PeriodLockCountRow(
    string Module, I18nText ModuleName, int? Records, int? Open, bool Scoped, bool HasRecords, bool HasOpen);

/// <summary>
/// 鎖前檢查與改定義的影響。<see cref="From"/>（不含）到 <see cref="To"/>（含）；<see cref="Blocked"/> 為真表示有未完成的記錄、鎖定組又不允許
/// （以全部記錄判斷）。<see cref="OpenTotal"/> 只在每個成員的筆數都是全部記錄時才有值，否則 null（不透露呼叫者看不到的筆數）；
/// 有值時是各成員 <see cref="PeriodLockCountRow.Open"/> 的合計，和成員筆數來自同一次查詢（#539 修正第三輪）。
/// </summary>
public sealed record PeriodLockPreviewResponse(
    DateOnly? From, DateOnly? To, IReadOnlyList<PeriodLockCountRow> Members, int? OpenTotal, bool HasOpen, bool Blocked)
{
    public static PeriodLockPreviewResponse Empty(DateOnly? from, DateOnly? to) => new(from, to, [], 0, false, false);

    /// <summary>
    /// 組回應：擋不擋看全部未完成筆數（鎖定守衛的全量判斷）；回給呼叫者的總數只在全部成員都是完整筆數時才給，
    /// 且由公開的成員筆數合計，不用全量判斷的結果（兩者讀取時間點不同，混用會讓總數和成員筆數對不起來）。
    /// </summary>
    public static PeriodLockPreviewResponse Of(DateOnly? from, DateOnly? to, IReadOnlyList<PeriodLockCount> counts, bool allowOpen)
    {
        var openAll = counts.Sum(c => c.OpenAll);
        var exact = counts.All(c => c.Row.Open is not null && !c.Row.Scoped);
        return new(from, to, counts.Select(c => c.Row).ToList(), exact ? counts.Sum(c => c.Row.Open!.Value) : null, openAll > 0, openAll > 0 && !allowOpen);
    }
}

/// <summary>計數結果：回給呼叫者的列，與伺服器判斷擋下用的全部未完成筆數（不回給呼叫者）。</summary>
public sealed record PeriodLockCount(PeriodLockCountRow Row, int OpenAll);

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
/// 小型企業每月單據量在千筆級，第一版不另建索引查詢。擋不擋以全部記錄判斷；回給呼叫者的筆數照他對模組的讀取權、資料範圍與
/// 依據欄位可見性（<see cref="MatchDisclosure.ModuleViewAsync"/>，讀不到權限一律當看不到），以一次帶範圍、同時帶出進行中簽核的查詢重算（#539 修正第一、二輪）。
/// </summary>
public sealed class PeriodLockCounter(
    IRecordRepository records, IApprovalInstanceRepository instances, PeriodLockIndex index, MatchDisclosure disclosure)
{
    public async Task<PeriodLockCount> CountAsync(
        Module module, Field dateField, IReadOnlyCollection<long> openStates, DateOnly? from, DateOnly to, CancellationToken ct)
    {
        var pending = (await instances.ListPendingByModulesAsync([module.Id], ct)).Select(p => p.RecordId).ToHashSet();
        var (hits, open) = (new List<long>(), new List<long>());
        void Tally(long id, string valuesJson, bool pendingApproval, List<long> inPeriod, List<long> unfinished)
        {
            var values = RecordValueProcessor.Parse(valuesJson);
            if (PeriodLockRules.DateOf(dateField, values, index.BusinessOffset) is not { } date || date > to || (from is { } f && date <= f)) return;
            inPeriod.Add(id);
            if (pendingApproval || (module.Workflow?.StateOf(values) is { } state && openStates.Contains(state))) unfinished.Add(id);
        }
        // 全量（鎖定守衛用，語意不變）：值與進行中簽核分兩次讀
        var live = await records.ListLiveValuesAsync(module.Id, ct);
        foreach (var row in live) Tally(row.Id, row.ValuesJson, pending.Contains(row.Id), hits, open);
        var (hasRecords, hasOpen) = (hits.Count > 0, open.Count > 0);
        var view = await disclosure.ModuleViewAsync(module, ct);
        if (view is null || !view.CanSee(dateField))
            return new(new PeriodLockCountRow(module.Key, module.NameI18n, null, null, false, hasRecords, hasOpen), open.Count);
        // 未完成看狀態欄位：狀態欄位對他隱藏時不回未完成筆數（複審必修 1）。進行中簽核照記錄的簽核可見性
        // （GetRecordApprovalHandler：有讀取權且在資料範圍內就看得到全部實例），下面只數範圍內的記錄即符合
        var openShown = openStates.Count == 0 || module.Workflow is not { } wf || !view.HiddenFieldIds.Contains(wf.StatusFieldId);
        // 回給呼叫者的筆數另以一次查詢重算（#539 修正第一、二、三輪）：記錄集合、日期、工作流程狀態、進行中簽核與資料範圍都取自同一次查詢
        // （不沿用全量那次的 Id 清單，免得漏掉兩次讀取之間新增或恢復的記錄）；全量判斷的結果只留給鎖定守衛
        var (shownHits, shownOpen) = (new List<long>(), new List<long>());
        foreach (var row in await records.ListInScopeWithPendingAsync(module.Id, view.HeaderScope(module), ct))
            Tally(row.Id, row.ValuesJson, row.PendingApproval, shownHits, shownOpen);
        return new(new PeriodLockCountRow(
            module.Key, module.NameI18n, shownHits.Count, openShown ? shownOpen.Count : null, !view.Records.IsAll, hasRecords, hasOpen), open.Count);
    }
}
