using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.PeriodLockService;

/// <summary>期間鎖定頁（s3b 設計 §11）：自己有授權的鎖定組，系統管理員看全部。</summary>
public sealed record ListPeriodLocksRequest : IRequest<ServiceResult>;

/// <summary>鎖前檢查：新舊鎖定日之間各成員新增鎖定與未完成的筆數。鎖定或解鎖授權都可以看。</summary>
public sealed record PreviewPeriodLockRequest(string Code, DateOnly? Through) : IRequest<ServiceResult>;

/// <summary>鎖定（往後移）或解鎖（往前移或清空，<see cref="Through"/> 為 null＝全部解鎖）。稽核動作依方向換成 lock／unlock。</summary>
public sealed record SetPeriodLockThroughRequest(string Code, DateOnly? Through, string? Reason, string? RowVersion)
    : IRequest<ServiceResult>, ITransactionalRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("periodLock.lock", AuditTargets.PeriodLock, Code);
}

public sealed record GetPeriodLockHistoryRequest(string Code, int Page, int PageSize) : IRequest<ServiceResult>;

/// <summary>成員：模組代碼、依據欄位鍵、未完成狀態（狀態選項 Id）。</summary>
public sealed record PeriodLockMemberInput(string? Module, string? DateField, List<long>? OpenStates);

/// <summary>定義（系統管理員）：代號只在新增時用，之後不能改。</summary>
public sealed record PeriodLockDefinitionInput(
    string? Code, I18nText? Name, List<PeriodLockMemberInput>? Members, List<long>? LockGroups, List<long>? UnlockGroups, bool AllowOpenRecords);

/// <summary>改定義前的影響（§4.6「改定義」）：改完之後會變成已鎖定的筆數與其中未完成的筆數。</summary>
public sealed record PreviewPeriodLockDefinitionRequest(string? Code, PeriodLockDefinitionInput Input)
    : IRequest<ServiceResult>, ISystemAdminRequest;

public sealed record CreatePeriodLockRequest(PeriodLockDefinitionInput Input)
    : IRequest<ServiceResult>, ISystemAdminRequest, IPermissionAdminRequest, ITransactionalRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("periodLock.create", AuditTargets.PeriodLock, Input?.Code);
}

public sealed record UpdatePeriodLockRequest(string Code, PeriodLockDefinitionInput Input, string? RowVersion)
    : IRequest<ServiceResult>, ISystemAdminRequest, IPermissionAdminRequest, ITransactionalRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("periodLock.update", AuditTargets.PeriodLock, Code);
}

public sealed record DeletePeriodLockRequest(string Code)
    : IRequest<ServiceResult>, ISystemAdminRequest, IPermissionAdminRequest, ITransactionalRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("periodLock.delete", AuditTargets.PeriodLock, Code);
}
