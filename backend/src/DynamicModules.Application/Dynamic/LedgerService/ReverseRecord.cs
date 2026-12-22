using DynamicModules.Domain.Authorization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Common.Time;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Application.Dynamic.LedgerService;

/// <summary>沖銷一筆分錄：新增一筆鏡像分錄（設計 §6.3）。Values 只能覆寫說明性欄位。</summary>
public record ReverseRecordRequest(long Id, Dictionary<string, JsonElement?>? Values) : IRequest<ServiceResult>, IReversalRequest;

public record LedgerLink(long Id, string Title);

/// <summary>
/// Reversible：這筆能不能被目前使用者沖銷（分錄、不是沖銷分錄、尚未被沖銷、有 Add 與 Read 權限）。
/// ReverseDates：能沖銷、而且原紀錄落在鎖定期間時，沖銷紀錄會改填的日期（只列呼叫者看得到的欄位，s3b §4.6、§12.2）。
/// </summary>
public record RecordLedgerResponse(bool Reversible, LedgerLink? ReversedBy, LedgerLink? Reverses, IReadOnlyList<ReversalDate>? ReverseDates = null);

/// <summary>沖銷紀錄會改填的依據欄位：欄位鍵、標籤、改填的值。</summary>
public record ReversalDate(string Field, I18nText Label, string Value);

public record GetRecordLedgerRequest(long Id) : IRequest<ServiceResult>;

public class ReverseRecordHandler(
    ILedgerRepository ledgers, IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard,
    LedgerReverser reverser, IUnitOfWork uow, IBusinessTime time, IRequestHandler<CreateRecordRequest, ServiceResult> create)
    : IRequestHandler<ReverseRecordRequest, ServiceResult>
{
    public const string NotLedger = "這個模組不是流水帳，不能沖銷";
    public const string AlreadyReversed = "這筆紀錄已經沖銷過了";
    public const string IsReversal = "沖銷紀錄本身不能再被沖銷；要重新入帳請新增一筆";

    public async Task<ServiceResult> Handle(ReverseRecordRequest request, CancellationToken ct)
    {
        // 看不到這筆就和不存在相同（#15）；「不是分錄」的 409 在看得到之後才回，不洩漏 id 屬於哪種模組
        if (await RecordReadGate.ReadAsync(request.Id, records, modules, guard, ct) is not { } seen) return RecordReadGate.NotFound();
        var (record, module, perms) = seen;
        var ledger = await ledgers.GetByModuleAsync(module.Id, ct);
        if (ledger is null) return ServiceResult.Conflict(NotLedger);
        if (await ModuleGate.RejectUnwritableAsync(module, guard, ct) is { } blocked) return blocked;

        var add = await guard.AuthorizeAsync(module, PermissionAction.Add, ct);
        if (add.Permissions is null) return add.Denied!;

        var values = RecordValueProcessor.Parse(record.ValuesJson);
        var reversalKey = $"f_{ledger.Definition.ReversalFieldId}";
        if (values.TryGetValue(reversalKey, out var rv) && rv is { ValueKind: not JsonValueKind.Null }
            || await ledgers.FindReversalByAsync(record.Id, ct) is not null)
            return ServiceResult.Conflict(IsReversal);
        if (await ledgers.FindReversalOfAsync(record.Id, ct) is not null) return ServiceResult.Conflict(AlreadyReversed);

        var plan = await reverser.PlanAsync(module, ledger, record, perms, request.Values, ct);
        if (plan.Conflict is not null) return ServiceResult.Conflict(plan.Conflict);
        if (plan.Errors.Count > 0) return ServiceResult.Invalid(plan.Errors);

        var created = await create.Handle(
            // 鏡射值（含沖銷欄位）以系統填入處理：欄位對使用者隱藏或唯讀時，一般新增會忽略該欄位而套預設值，
            // 沖銷就不再是精確抵銷。使用者覆寫的值不在 Mirrored 裡，照他自己的欄位權限與唯讀設定走一般新增。
            new CreateRecordRequest(module.Key, plan.Values, null, plan.Details.Count > 0 ? plan.Details : null, plan.Mirrored, Mirrors: true), ct);
        if (!created.IsSuccess) return created;

        ledgers.AddReversal(new LedgerReversal
        {
            OriginalRecordId = record.Id, ReversalRecordId = ((DynamicRecordResponse)created.Data!).Id, CreatedTime = time.Now
        });
        try
        {
            await uow.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            return ServiceResult.Conflict(AlreadyReversed);
        }
        return created;
    }
}

public class GetRecordLedgerHandler(
    ILedgerRepository ledgers, IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, LedgerReverser reverser)
    : IRequestHandler<GetRecordLedgerRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetRecordLedgerRequest request, CancellationToken ct)
    {
        // 看不到這筆就和不存在相同（#15）
        if (await RecordReadGate.ReadAsync(request.Id, records, modules, guard, ct) is not { } seen) return RecordReadGate.NotFound();
        var (record, module, perms) = seen;

        var ledger = await ledgers.GetByModuleAsync(module.Id, ct);
        if (ledger is null) return ServiceResult.Success(new RecordLedgerResponse(false, null, null));

        var titleIds = module.TitleFieldIds();
        var titleVisible = module.Blocks.SelectMany(b => b.Fields).Where(f => titleIds.Contains(f.Id)).All(perms.CanSee);
        async Task<LedgerLink?> Link(long? id)
        {
            // 沖銷單與原單同模組；範圍判斷與取值同一次查詢（#539），標題不用不帶範圍先讀到的
            if (id is not { } rid
                || (await records.ListInScopeAsync(module.Id, [rid], perms.Records, ct)).FirstOrDefault() is not { DeleteFlag: false } r) return null;
            return new LedgerLink(r.Id, titleVisible ? r.Title : "");
        }

        var reversedBy = await ledgers.FindReversalOfAsync(record.Id, ct);
        var reverses = await ledgers.FindReversalByAsync(record.Id, ct);
        var canAdd = (await guard.AuthorizeAsync(module, PermissionAction.Add, ct)).Permissions is not null;
        var reversible = canAdd && reversedBy is null && reverses is null && module.IsWritable();
        var dates = reversible
            ? (await reverser.LockedDateReplacementsAsync(module, RecordValueProcessor.Parse(record.ValuesJson), ct))
                .Where(x => perms.CanSee(x.Field)).Select(x => new ReversalDate(x.Field.Key, x.Field.LabelI18n, x.Value)).ToList()
            : [];
        return ServiceResult.Success(new RecordLedgerResponse(
            reversible, await Link(reversedBy?.ReversalRecordId), await Link(reverses?.OriginalRecordId), dates.Count > 0 ? dates : null));
    }
}
