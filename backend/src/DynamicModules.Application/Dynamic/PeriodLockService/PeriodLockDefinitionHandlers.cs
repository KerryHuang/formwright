using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.PeriodLocks;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.PeriodLockService;

/// <summary>驗證過的成員：模組、依據欄位、未完成狀態。</summary>
public sealed record ResolvedPeriodLockMember(Module Module, Field DateField, List<long> OpenStates);

/// <summary>
/// 鎖定組定義的驗證（§4.8，可寫死清單第 8 點）：代號格式與唯一、名稱、成員是存在的非明細模組且不重複、依據欄位是該模組自己啟用中的
/// 日期或日期時間欄位（不收公式、帶出、沿參照）、未完成狀態是該模組狀態流程的選項、群組存在；新增時鎖定組數不超過政策上限。
/// </summary>
public sealed partial class PeriodLockDefinitionValidator(
    IModuleRepository modules, IAccountRepository accounts, IPeriodLockRepository repository, RequiredTextGuard requiredText,
    CachedSystemPolicy policies)
{
    /// <summary>代號的字數上限；改下面的格式時一起改（<c>CodeLimitMessagesTests</c> 核對）。<c>GET /me</c> 帶給畫面提示（#591）。</summary>
    public const int CodeMax = 40;

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9-]{1,39}$")]
    private static partial Regex CodePattern();

    public static bool IsValidCode(string? code) => code is not null && CodePattern().IsMatch(code);

    /// <summary>依據欄位可以當成員依據（§4.8）：啟用中的日期或日期時間，不是帶出或沿參照的值。</summary>
    public static bool IsValidDateField(Field f) =>
        f.Status == FieldStatus.Active && PeriodLockRules.IsDateField(f) && f.Config.Fill is null && f.Config.Lookup is null && f.Config.DerivedFrom is null;

    public async Task<(List<ResolvedPeriodLockMember> Members, Dictionary<string, MessageRef[]> Errors)> ValidateAsync(
        PeriodLockDefinitionInput input, PeriodLockGroup? existing, CancellationToken ct)
    {
        var errors = new Dictionary<string, MessageRef[]>();
        if (existing is null)
        {
            if (!IsValidCode(input.Code)) errors["code"] = [MessageRef.Of(MessageText.PeriodLockCodeInvalid)];
            else if (await repository.GetTrackedAsync(input.Code!, ct) is not null) errors["code"] = [MessageRef.Of(MessageText.PeriodLockCodeTaken)];
            var max = await policies.IntAsync(PolicyCatalog.DesignMaxPeriodLockGroups, ct);
            if (await repository.CountAsync(ct) >= max) errors["_record"] = [PeriodLockMessages.TooMany(max)];
        }
        if (ReportRules.CheckName(requiredText, input.Name, existing?.NameI18n) is { } nameError) errors["name"] = [nameError];

        var members = new List<ResolvedPeriodLockMember>();
        var seen = new HashSet<long>();
        for (var i = 0; i < (input.Members?.Count ?? 0); i++)
        {
            var m = input.Members![i];
            var module = m.Module is null ? null : await modules.GetByKeyAsync(m.Module, includeChildren: true, ct);
            if (module is null || ModuleRelations.IsDetail(module))
            {
                errors[$"members[{i}].module"] = [MessageRef.Of(MessageText.PeriodLockMemberModuleInvalid)];
                continue;
            }
            if (PlanService.PlanRunGuard.RestrictedText(module, MessageText.PlanSettingPeriodLock) is { } planRun)
            {
                errors[$"members[{i}].module"] = [planRun];
                continue;
            }
            if (!seen.Add(module.Id))
            {
                errors[$"members[{i}].module"] = [MessageRef.Of(MessageText.PeriodLockMemberDuplicate)];
                continue;
            }
            var field = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Key == m.DateField);
            if (field is null || !IsValidDateField(field))
            {
                errors[$"members[{i}].dateField"] = [MessageRef.Of(MessageText.PeriodLockDateFieldInvalid)];
                continue;
            }
            var states = (m.OpenStates ?? []).Distinct().ToList();
            if (states.Count > 0 && (module.Workflow is not { } wf || states.Any(s => wf.States.All(x => x.OptionId != s))))
            {
                errors[$"members[{i}].openStates"] = [MessageRef.Of(MessageText.PeriodLockOpenStateInvalid)];
                continue;
            }
            members.Add(new ResolvedPeriodLockMember(module, field, states));
        }
        var groups = (input.LockGroups ?? []).Concat(input.UnlockGroups ?? []).Distinct().ToList();
        if (groups.Count > 0 && !await accounts.GroupsExistAsync(groups, ct))
            errors["lockGroups"] = [MessageRef.Of(MessageText.PeriodLockUserGroupInvalid)];
        return (members, errors);
    }
}

/// <summary>
/// 存定義：新增鎖定組（鎖定日空白）、或改既有鎖定組的名稱、成員、授權與 <c>AllowOpenRecords</c>。鎖定日、歷程、AppId 不在這裡改。
/// 已鎖定的鎖定組改成員時，算「改完之後會變成已鎖定的記錄」：其中有未完成的且不允許時 409（§4.6「改定義」）。寫一筆 <c>define</c> 歷程。
/// </summary>
public sealed class PeriodLockDefinitionWriter(
    IPeriodLockRepository repository, PeriodLockCounter counter, PeriodLockIndex index, IBusinessTime time, ICurrentUser user,
    IOperationContext operation, IUnitOfWork uow)
{
    /// <summary>成員變動之後新被鎖定的筆數（新成員或依據欄位、未完成狀態改了的成員，從頭數到鎖定日）。</summary>
    public async Task<PeriodLockPreviewResponse> ImpactAsync(
        PeriodLockGroup? group, IReadOnlyList<PeriodLockMember> before, IReadOnlyList<ResolvedPeriodLockMember> after, bool allowOpen, CancellationToken ct)
    {
        if (group?.LockedThrough is not { } through) return PeriodLockPreviewResponse.Empty(null, null);
        var counts = new List<PeriodLockCount>();
        foreach (var m in after)
        {
            var old = before.FirstOrDefault(b => b.ModuleId == m.Module.Id);
            if (old is not null && old.DateFieldId == m.DateField.Id && old.OpenStateOptionIds.Order().SequenceEqual(m.OpenStates.Order())) continue;
            counts.Add(await counter.CountAsync(m.Module, m.DateField, m.OpenStates, null, through, ct));
        }
        return PeriodLockPreviewResponse.Of(null, through, counts, allowOpen);
    }

    /// <summary>把成員與授權換成輸入的內容（逐列追蹤增刪，授權表走寫入許可），寫歷程，存檔。</summary>
    public async Task SaveAsync(
        PeriodLockGroup group, IReadOnlyList<ResolvedPeriodLockMember> members, IReadOnlyCollection<long> lockGroups,
        IReadOnlyCollection<long> unlockGroups, CancellationToken ct)
    {
        if (group.Id == 0) await uow.CommitAsync(ct);   // 先拿到 Id
        var oldMembers = await repository.ListMembersTrackedAsync(group.Id, ct);
        foreach (var m in oldMembers.Where(o => members.All(n => n.Module.Id != o.ModuleId))) repository.RemoveMember(m);
        foreach (var n in members)
        {
            if (oldMembers.FirstOrDefault(o => o.ModuleId == n.Module.Id) is { } o)
            {
                o.DateFieldId = n.DateField.Id;
                o.OpenStateOptionIds = n.OpenStates;
            }
            else repository.AddMember(new PeriodLockMember { GroupId = group.Id, ModuleId = n.Module.Id, DateFieldId = n.DateField.Id, OpenStateOptionIds = n.OpenStates });
        }
        var oldGrants = await repository.ListGrantsTrackedAsync(group.Id, ct);
        var wanted = lockGroups.Concat(unlockGroups).Distinct().ToList();
        foreach (var g in oldGrants.Where(g => !wanted.Contains(g.UserGroupId))) repository.RemoveGrant(g);
        foreach (var id in wanted)
        {
            var grant = oldGrants.FirstOrDefault(g => g.UserGroupId == id);
            if (grant is null) repository.AddGrant(grant = new PeriodLockGrant { GroupId = group.Id, UserGroupId = id });
            grant.CanLock = lockGroups.Contains(id);
            grant.CanUnlock = unlockGroups.Contains(id);
        }
        repository.AddHistory(new PeriodLockHistory
        {
            GroupId = group.Id, Action = PeriodLockHistory.Define, FromDate = group.LockedThrough, ToDate = group.LockedThrough,
            UserId = user.UserId, CreatedTime = time.Now, OperationId = operation.OperationId,
        });
        await uow.CommitAsync(ct);
        await index.ReloadAsync(ct);
    }
}

public sealed class PreviewPeriodLockDefinitionHandler(PeriodLockDefinitionValidator validator, PeriodLockDefinitionWriter writer, IPeriodLockRepository repository)
    : IRequestHandler<PreviewPeriodLockDefinitionRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(PreviewPeriodLockDefinitionRequest request, CancellationToken ct)
    {
        var group = request.Code is null ? null : await repository.GetTrackedAsync(request.Code, ct);
        if (request.Code is not null && group is null) return PeriodLockLookup.NotFound;
        var (members, errors) = await validator.ValidateAsync(request.Input, group, ct);
        if (errors.Count > 0) return ServiceResult.Invalid(errors);
        var before = group is null ? [] : await repository.ListMembersTrackedAsync(group.Id, ct);
        return ServiceResult.Success(await writer.ImpactAsync(group, before, members, request.Input.AllowOpenRecords, ct));
    }
}

public sealed class CreatePeriodLockHandler(
    PeriodLockDefinitionValidator validator, PeriodLockDefinitionWriter writer, IPeriodLockRepository repository, IBusinessTime time,
    ICurrentUser user, AuditContext audit, RequestLocale requestLocale) : IRequestHandler<CreatePeriodLockRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CreatePeriodLockRequest request, CancellationToken ct)
    {
        var (members, errors) = await validator.ValidateAsync(request.Input, null, ct);
        if (errors.Count > 0) return ServiceResult.Invalid(errors);
        var group = new PeriodLockGroup { Code = request.Input.Code!, NameI18n = request.Input.Name!.Compacted(), AllowOpenRecords = request.Input.AllowOpenRecords };
        group.StampCreated(user.UserId, time.Now);
        repository.Add(group);
        await writer.SaveAsync(group, members, request.Input.LockGroups ?? [], request.Input.UnlockGroups ?? [], ct);
        audit.Target(label: group.NameI18n.Resolve(requestLocale.SystemDefault));
        audit.Describe(null, request.Input);
        return ServiceResult.Created(new { group.Code, group.RowVersion });
    }
}

public sealed class UpdatePeriodLockHandler(
    PeriodLockDefinitionValidator validator, PeriodLockDefinitionWriter writer, IPeriodLockRepository repository, IBusinessTime time,
    ICurrentUser user, AuditContext audit, RequestLocale requestLocale, IPeriodLockRowLocks rowLocks)
    : IRequestHandler<UpdatePeriodLockRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdatePeriodLockRequest request, CancellationToken ct)
    {
        var group = await repository.GetTrackedAsync(request.Code, ct);
        if (group is null) return PeriodLockLookup.NotFound;
        await rowLocks.ExclusiveAsync(group.Id, ct);
        if (request.RowVersion != group.RowVersion) return ServiceResult.Conflict(PeriodLockMessages.Of(MessageText.PeriodLockStale), "stale");
        var (members, errors) = await validator.ValidateAsync(request.Input, group, ct);
        if (errors.Count > 0) return ServiceResult.Invalid(errors);
        var before = await repository.ListMembersTrackedAsync(group.Id, ct);
        var impact = await writer.ImpactAsync(group, before, members, request.Input.AllowOpenRecords, ct);
        if (impact.Blocked) return ServiceResult.ConflictWith(PeriodLockMessages.DefineOpenRecords(impact.OpenTotal), impact, "periodLockOpenRecords");

        group.NameI18n = request.Input.Name!.Compacted();
        group.AllowOpenRecords = request.Input.AllowOpenRecords;
        group.RowVersion = Guid.NewGuid().ToString();
        group.StampModified(user.UserId, time.Now);
        await writer.SaveAsync(group, members, request.Input.LockGroups ?? [], request.Input.UnlockGroups ?? [], ct);
        audit.Target(label: group.NameI18n.Resolve(requestLocale.SystemDefault));
        audit.Describe(null, request.Input);
        return ServiceResult.Success(new { group.Code, group.RowVersion });
    }
}

/// <summary>刪除系統管理員自建的鎖定組（含成員、授權、歷程；稽核另存）。積木包宣告的鎖定組隨積木包刪除，這裡擋下。</summary>
public sealed class DeletePeriodLockHandler(
    IPeriodLockRepository repository, IAppRepository apps, IUnitOfWork uow, PeriodLockIndex index, AuditContext audit, RequestLocale requestLocale,
    IPeriodLockRowLocks rowLocks) : IRequestHandler<DeletePeriodLockRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DeletePeriodLockRequest request, CancellationToken ct)
    {
        var group = await repository.GetTrackedAsync(request.Code, ct);
        if (group is null) return PeriodLockLookup.NotFound;
        if (group.AppId is { } appId)
        {
            var app = (await apps.ListAsync(ct)).FirstOrDefault(a => a.Id == appId);
            return ServiceResult.Invalid("_record", PeriodLockMessages.AppOwned(app?.NameI18n ?? new()));
        }
        await rowLocks.ExclusiveAsync(group.Id, ct);
        audit.Target(label: group.NameI18n.Resolve(requestLocale.SystemDefault));
        await repository.RemoveGroupAsync(group, ct);
        await uow.CommitAsync(ct);
        await index.ReloadAsync(ct);
        return ServiceResult.Success();
    }
}
