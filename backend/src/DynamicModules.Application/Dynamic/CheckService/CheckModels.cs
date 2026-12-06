using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.CheckService;

public record CheckInput(string Key, I18nText Name, string ModuleKey, bool Active, CheckDefinition Definition);

public record CheckResponse(string Key, I18nText Name, string ModuleKey, bool Active, CheckDefinition Definition, IReadOnlyList<string> Notices);

public static class CheckMapping
{
    public static CheckResponse ToResponse(this ModuleCheck c, string moduleKey, IReadOnlyList<string>? notices = null) =>
        new(c.Key, c.NameI18n, moduleKey, c.Active, c.Definition, notices ?? []);
}

/// <param name="Designer">從設計器畫面來的（控制器帶 true）：只能由積木包宣告的設定（onEnter）不收（fix2 N11）。</param>
public record CreateCheckRequest(CheckInput Input, bool Designer = false) : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, IMasterDesignRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("check.create", AuditTargets.Check, Input?.Key);
    public IReadOnlyList<MasterDesignTarget> MasterTargets => [new(ModuleKey: Input.ModuleKey)];
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

/// <summary>更新時代碼與模組不能改。</summary>
public record UpdateCheckRequest(string Key, CheckInput Input, bool Designer = false) : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, IMasterDesignRequest, IAuditedRequest
{
    /// <summary>請求本文明確帶了 <c>"definition": { "onEnter": null }</c>（清掉），不是省略（最終審查 F契2）；控制器讀原始 JSON 判斷。</summary>
    public bool OnEnterExplicitNull { get; init; }

    public AuditAction Audit => AuditAction.For("check.update", AuditTargets.Check, Key);
    public IReadOnlyList<MasterDesignTarget> MasterTargets => [new(CheckKey: Key), new(ModuleKey: Input.ModuleKey)];
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

public record DeleteCheckRequest(string Key) : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, IMasterDesignRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("check.delete", AuditTargets.Check, Key);
    public IReadOnlyList<MasterDesignTarget> MasterTargets => [new(CheckKey: Key)];
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

public record GetChecksRequest(string? Key = null, string? ModuleKey = null) : IRequest<ServiceResult>, IDesignerRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

/// <summary>試跑：目前已違規的組（至多 50 組），只回報不阻擋。Truncated 表示還有沒掃完的部分。Value／Limit 的來源使用者看不到時是 null，回應 JSON 省略該欄位（全域 WhenWritingNull；#85 審查）。</summary>
public record CheckViolation(decimal? Value, decimal? Limit, string Message);

public record CheckScanResponse(IReadOnlyList<CheckViolation> Violations, bool Truncated);

public record ScanCheckRequest(string Key) : IRequest<ServiceResult>, IDesignerRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}
