using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.AppService.Commands;

public record CloseAppRequest(string Key, bool Cascade)
    : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, ISystemAdminRequest, IPermissionAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("app.close", AuditTargets.App, Key);
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

/// <summary>
/// 關閉：Active 的成員模組改 Closed（Draft、Inactive 是客戶自己決定的狀態，保持原狀），資料、設定、權限、流水號全部不動，
/// Program.Active 也不動（讀取還要靠它通過守門員）。已經關閉再關閉回 200 且不變更。
/// </summary>
public class CloseAppHandler(
    IAppRepository apps, IModuleRepository modules, AppDependencyChecker dependencies, AppResponseBuilder builder,
    IUnitOfWork uow, ICurrentUser user, IBusinessTime time, IntegrationReconciler integrations, MasterLifecycle lifecycle, DynamicModules.Application.Common.RequestLocale requestLocale)
    : IRequestHandler<CloseAppRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CloseAppRequest request, CancellationToken ct)
    {
        var app = await apps.GetByKeyAsync(request.Key, ct);
        if (app is null) return ServiceResult.NotFound(AppMessages.NotFound);
        if (app.Kind == AppKind.Master) return ServiceResult.Conflict(AppMessages.MasterManaged);
        if (app.Status == AppStatus.Closed)
            return ServiceResult.Success(new CloseAppResponse(await builder.BuildAsync(app, true, null, ct), [], []));

        var warnings = new List<string>();
        var dependents = await dependencies.DependentsOfAsync(app, ct, forClose: true);
        if (dependents.Apps.Count > 0 && !request.Cascade)
            return ServiceResult.ConflictWith("有其他積木包依賴它，請先關閉它們，或選擇連帶關閉",
                new { dependents = dependents.Apps.Select(a => a.Key).ToList() });
        warnings.AddRange(dependents.UnaffiliatedReferrers.Select(k => $"自建模組「{k}」有欄位參照這個積木包，關閉後它無法新增指向這裡的資料"));

        var toClose = request.Cascade ? await dependencies.CascadeOrderAsync(app, ct) : [app];
        foreach (var target in toClose)
        {
            foreach (var member in target.Modules)
            {
                var module = await modules.GetByIdAsync(member.ModuleId, includeChildren: false, ct);
                if (module is not { Status: ModuleStatus.Active }) continue;
                module.Status = ModuleStatus.Closed;
                module.TouchVersion(user.UserId, time.Now);
            }
            target.Status = AppStatus.Closed;
            target.TouchRowVersion();
            target.StampModified(user.UserId, time.Now);
        }
        await uow.CommitAsync(ct);
        // 共用主檔跟著使用者：沒有 Open 的使用者就一起關閉；關閉的應用程式授予的寫入動作從主檔模組收回（§6、§7）
        foreach (var master in await lifecycle.RecomputeAsync(ct))
            warnings.Add($"共用主檔「{master.NameI18n.Resolve(requestLocale.Current)}」已沒有開啟中的積木包使用，一起關閉（資料唯讀保留）");
        warnings.AddRange(await integrations.ReconcileAsync(ct));
        return ServiceResult.Success(new CloseAppResponse(await builder.BuildAsync(app, true, null, ct),
            toClose.Select(a => a.Key).ToList(), warnings));
    }
}

public record ReopenAppRequest(string Key)
    : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, ISystemAdminRequest, IPermissionAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("app.reopen", AuditTargets.App, Key);
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}

/// <summary>
/// 重新開啟：它依賴的應用程式與模組都必須是 Open／Active，成員模組 Closed 改回 Active。關閉期間資料與設定沒有被動過，
/// 所以只是狀態翻回去。連帶關閉的依賴者不會自動重新開啟。
/// </summary>
public class ReopenAppHandler(
    IAppRepository apps, IModuleRepository modules, IProgramRepository programs, AppDependencyChecker dependencies,
    AppResponseBuilder builder, IUnitOfWork uow, ICurrentUser user, IBusinessTime time, IntegrationReconciler integrations,
    MasterLifecycle lifecycle, References.FromUserSync fromUser) : IRequestHandler<ReopenAppRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ReopenAppRequest request, CancellationToken ct)
    {
        var app = await apps.GetByKeyAsync(request.Key, ct);
        if (app is null) return ServiceResult.NotFound(AppMessages.NotFound);
        if (app.Kind == AppKind.Master) return ServiceResult.Conflict(AppMessages.MasterManaged);
        if (app.Status == AppStatus.Open) return ServiceResult.Success(await builder.BuildAsync(app, true, null, ct));

        var requirement = await dependencies.CheckRequirementsAsync(app.Requires, ct);
        if (requirement.Missing.Count > 0)
            return ServiceResult.ConflictWith("它依賴的積木包或模組還沒有開啟", new { missingDependencies = requirement.Missing });

        foreach (var member in app.Modules)
        {
            var module = await modules.GetByIdAsync(member.ModuleId, includeChildren: false, ct);
            if (module is not { Status: ModuleStatus.Closed }) continue;
            module.Status = ModuleStatus.Active;
            if (await programs.GetAsync(module.ProgramCode, ct) is { } program) program.Active = true;
            module.TouchVersion(user.UserId, time.Now);
        }
        app.Status = AppStatus.Open;
        app.TouchRowVersion();
        app.StampModified(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        // 主檔若已關閉先重開（閉包重算），它授予的寫入動作恢復（§6、§7）
        await lifecycle.RecomputeAsync(ct);
        // 調和與重開重算是同一批：全部寫完才統一檢查一次（s2e §4.9，複審 R9）
        using var batch = integrations.BeginRecomputeBatch();
        var warnings = await integrations.ReconcileAsync(ct);
        // 履約欄位整批重算（s2e §4.4「重開的接點」）：調和之後、同一交易；依賴失效整個回 409，積木包維持關閉
        if (await integrations.RecomputeAsync(app.Modules.Select(m => m.ModuleId), ct, Domain.Entities.Dynamic.HistoryCauses.AppReopen) is { } broken)
            return ServiceResult.Conflict(MessageRef.Of(MessageText.TraceTotalDependencyBroken, broken));
        // 關閉期間的組織異動沒寫進 follow 欄位：重開時整批調和（HRM 設計 §7.2，T-03）
        if (await fromUser.SyncAsync(null, app.Modules.Select(m => m.ModuleId).ToList(), ct) > 0) await uow.CommitAsync(ct);
        await batch.CompleteAsync(ct);
        return ServiceResult.Success(await builder.BuildAsync(app, true, warnings, ct));
    }
}
