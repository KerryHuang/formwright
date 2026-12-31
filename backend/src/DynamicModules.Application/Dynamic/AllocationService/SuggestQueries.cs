using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.AllocationService;

/// <summary>依序建議（s2g5 C-06）：Dims 是前面的維度（餘額維度扣掉最後一個，依序），Need 是要分配的量。</summary>
public record GetSuggestionRequest(string BalanceModuleKey, IReadOnlyList<long?> Dims, decimal Need) : IRequest<ServiceResult>;

/// <summary>一筆建議：Dim 是最後一個維度的記錄（null＝空白，例：期初未分批）；Qty 是建議量，OnHand 是該候選的餘額（已扣排除條件）。</summary>
public sealed record SuggestionRow(AvailabilityDim? Dim, decimal Qty, decimal OnHand);

public sealed record SuggestionResponse(string BalanceModuleKey, decimal Need, decimal Suggested, IReadOnlyList<SuggestionRow> Rows);

/// <summary>
/// 授權同可用量（D-58、D-76 的 fail closed）：餘額帳要能讀、資料範圍是全部、數量與維度欄位看得到，否則 403 AvailabilityRestricted；
/// 前面維度的記錄要看得到；排序鍵所在的候選模組要能讀、範圍全部、排序欄位看得到（審查 R2），否則同樣 403；
/// 建議列的記錄看不到時只給 Id（標題 null）。沒宣告 suggest 回 404。
/// </summary>
public class GetSuggestionHandler(IModuleRepository modules, ILedgerRepository ledgers, IDynamicAccessGuard guard,
    AvailabilityCalculator calculator, AvailabilityAccess access, DueMarks dueMarks)
    : IRequestHandler<GetSuggestionRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetSuggestionRequest request, CancellationToken ct)
    {
        if (await modules.GetByKeyAsync(request.BalanceModuleKey, includeChildren: true, ct) is not { } balance
            || (await ledgers.GetByModuleAsync(balance.Id, ct))?.Definition.Balance is not { Suggest: not null } def)
            return ServiceResult.NotFound(MessageRef.Of(MessageText.LedgerNoSuggest));
        var fields = balance.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var read = await guard.AuthorizeAsync(balance, PermissionAction.Read, ct);
        if (read.Denied is { } denied) return denied;
        if (read.Permissions is not { Records.IsAll: true } p
            || def.Dims.Append(def.QtyFieldId).Any(id => !fields.TryGetValue(id, out var f) || !p.CanSee(f)))
            return ServiceResult.Forbidden(MessageRef.Of(MessageText.AvailabilityRestricted), MessageText.AvailabilityRestricted);
        if (request.Need <= 0 || request.Dims.Count != def.Dims.Count - 1 || request.Dims.Any(d => d is null))
            return ServiceResult.Invalid("dims", MessageRef.Of(MessageText.AvailabilityFilterInvalid));
        foreach (var id in request.Dims)
            if (await access.VisibleAsync(id!.Value, ct) is null) return ServiceResult.Forbidden();
        // 審查 R2：排序用的是候選記錄（最後一個維度指向的模組）的欄位，順序本身就會透露它們的值；
        // 候選模組要能讀、資料範圍是全部、排序欄位都看得到，否則和可用量一樣回 AvailabilityRestricted（fail closed，不只遮標題）
        if (await CandidatesRestrictedAsync(fields, def, ct))
            return ServiceResult.Forbidden(MessageRef.Of(MessageText.AvailabilityRestricted), MessageText.AvailabilityRestricted);

        List<(string? Key, decimal Qty, decimal OnHand)>? rows;
        try
        {
            rows = await calculator.SuggestAsync(balance, def,
                request.Dims.Select(d => (string?)d!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList(), request.Need, ct);
        }
        catch (AllocationIndexIncompleteException e) { return e.ToResult(); }
        if (rows is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.LedgerNoSuggest));
        var ids = rows.Where(r => r.Key is not null).Select(r => long.Parse(r.Key!, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        var dims = await DimsAsync(fields[def.Dims[^1]], ids, ct);
        var result = rows.Select(r => new SuggestionRow(
            r.Key is null ? null : dims[long.Parse(r.Key, System.Globalization.CultureInfo.InvariantCulture)], r.Qty, r.OnHand)).ToList();
        return ServiceResult.Success(new SuggestionResponse(balance.Key, request.Need, result.Sum(r => r.Qty), result));
    }

    /// <summary>
    /// 候選記錄的標題與到期標示，一次查回（#594）。範圍判斷與取值同一次查詢（#539）；看不到、已刪除或標題欄位隱藏的只給 Id。
    /// </summary>
    private async Task<IReadOnlyDictionary<long, AvailabilityDim>> DimsAsync(Field lastDim, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var result = ids.Distinct().ToDictionary(id => id, id => new AvailabilityDim(id, null));
        if (result.Count == 0 || lastDim.Config.RefTarget?.Key is not { } targetKey
            || await modules.GetByKeyAsync(targetKey, includeChildren: true, ct) is not { } target
            || await access.ReadPermissionsAsync(target.Id, ct) is not { } view) return result;
        var seen = await access.VisibleAmongAsync(target, result.Keys, ct);
        var due = await dueMarks.ForAsync(target, seen, view.HiddenFieldIds, ct);
        foreach (var r in seen)
            result[r.Id] = new AvailabilityDim(r.Id, target.TitleVisibleTo(view) ? r.Title : null) { DueState = due.GetValueOrDefault(r.Id) };
        return result;
    }

    private async Task<bool> CandidatesRestrictedAsync(Dictionary<long, Field> balanceFields, LedgerBalance def, CancellationToken ct)
    {
        if (def.Suggest is not { } suggest || suggest.Order.Count == 0) return false;
        if (!balanceFields.TryGetValue(def.Dims[^1], out var lastDim) || lastDim.Config.RefTarget?.Key is not { } targetKey
            || await modules.GetByKeyAsync(targetKey, includeChildren: true, ct) is not { } target)
            return true;
        var read = (await guard.AuthorizeAsync(target, PermissionAction.Read, ct)).Permissions;
        if (read is not { Records.IsAll: true }) return true;
        var targetFields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        return suggest.Order.Any(k => !targetFields.TryGetValue(k.FieldId, out var f) || !read.CanSee(f));
    }
}
