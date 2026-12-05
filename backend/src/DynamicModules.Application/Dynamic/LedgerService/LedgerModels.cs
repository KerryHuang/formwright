using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.LedgerService;

/// <summary>
/// Balance、Allocation（s2g4 C-06）只有積木包寫入（<see cref="SaveLedgerRequest.FromPackage"/>）時照宣告整份覆蓋；設計器存分錄設定時沿用現值（結構不在設計器編輯），
/// 政策（排除條件開關、守衛等級）走 <see cref="SaveLedgerPoliciesRequest"/>。
/// </summary>
public record LedgerInput(long ReversalFieldId, List<long> Negate, List<List<long>> Swap, bool ConfirmFreeze)
{
    public LedgerBalance? Balance { get; init; }
    public LedgerAllocationInput? Allocation { get; init; }
}

/// <summary>佔用的輸入：被佔用的餘額分錄用模組鍵。</summary>
public record LedgerAllocationInput(string BalanceModuleKey, long QtyFieldId, List<long> Dims, long? AltFieldId, LedgerGuard Guard);

/// <summary>佔用的回應：BalanceModuleKey 是被佔用的餘額分錄模組鍵。</summary>
public record LedgerAllocationResponse(string BalanceModuleKey, long QtyFieldId, List<long> Dims, long? AltFieldId, LedgerGuard Guard);

public record LedgerResponse(string ModuleKey, long ReversalFieldId, List<long> Negate, List<List<long>> Swap, int RecordCount)
{
    public LedgerBalance? Balance { get; init; }
    public LedgerAllocationResponse? Allocation { get; init; }
}

/// <summary>設計器改分錄的業務政策（s2g4 C-06，鐵則 2）：排除條件開關（依代號）與佔用守衛等級；沒帶的不改。</summary>
public record LedgerPoliciesInput(Dictionary<string, bool>? ExcludeActive, string? GuardSeverity);

public record SaveLedgerPoliciesRequest(string ModuleKey, LedgerPoliciesInput Input) : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, IMasterDesignRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("ledger.policies", AuditTargets.Module, ModuleKey);
    public IReadOnlyList<MasterDesignTarget> MasterTargets => [new(ModuleKey: ModuleKey)];
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

/// <param name="FromPackage">積木包開啟與升級：照輸入覆蓋餘額與佔用。只供內部使用，HTTP 綁定不到（審查 R5，比照 UpdateEventRequest）。</param>
public record SaveLedgerRequest(string ModuleKey, LedgerInput Input, bool FromPackage = false) : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, IMasterDesignRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("ledger.save", AuditTargets.Module, ModuleKey);
    public IReadOnlyList<MasterDesignTarget> MasterTargets => [new(ModuleKey: ModuleKey)];
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

public record DeleteLedgerRequest(string ModuleKey) : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, IMasterDesignRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("ledger.delete", AuditTargets.Module, ModuleKey);
    public IReadOnlyList<MasterDesignTarget> MasterTargets => [new(ModuleKey: ModuleKey)];
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

public record GetLedgerRequest(string ModuleKey) : IRequest<ServiceResult>, IDesignerRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}
