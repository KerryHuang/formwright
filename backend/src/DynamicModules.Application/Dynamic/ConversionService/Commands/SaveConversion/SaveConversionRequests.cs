using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using MediatR;

namespace DynamicModules.Application.Dynamic.ConversionService.Commands.SaveConversion;

/// <param name="Designer">設計器畫面送的（controller 設 true）：不能新設 fulfills（s2e §4.5 D-F3）；積木包安裝、升級、整合調和不設。</param>
public record CreateConversionRequest(ConversionInput Input, bool Designer = false) : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, IMasterDesignRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("conversion.create", AuditTargets.Conversion, Input?.Key);
    public IReadOnlyList<MasterDesignTarget> MasterTargets => [new(ModuleKey: Input.SourceModuleKey), new(ModuleKey: Input.TargetModuleKey)];
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

/// <summary>更新時代碼與來源、目標模組不能改（已轉出的單據靠它們追溯）。</summary>
public record UpdateConversionRequest(string Key, ConversionInput Input, bool Designer = false) : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, IMasterDesignRequest, IAuditedRequest
{
    /// <summary>請求本文明確帶了 <c>"lines": { "subLines": null }</c>（清掉），不是省略（最終審查 F契2）；控制器讀原始 JSON 判斷。</summary>
    public bool SubLinesExplicitNull { get; init; }

    public AuditAction Audit => AuditAction.For("conversion.update", AuditTargets.Conversion, Key);
    public IReadOnlyList<MasterDesignTarget> MasterTargets =>
        [new(ConversionKey: Key), new(ModuleKey: Input.SourceModuleKey), new(ModuleKey: Input.TargetModuleKey)];
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}
