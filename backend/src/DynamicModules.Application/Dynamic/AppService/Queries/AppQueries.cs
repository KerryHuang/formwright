using DynamicModules.Application.Dynamic.AppService.Upgrade;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using System.Text.Json;
using DynamicModules.Application.Dynamic.ExportService.Queries.ExportRecords;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.AppService.Queries;

public record GetAppPackagesRequest : IRequest<ServiceResult>, IDesignerRequest, ISystemAdminRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

public class GetAppPackagesHandler(AppPackageSource packages, IAppRepository apps, AppUpgradePreviewer upgrades)
    : IRequestHandler<GetAppPackagesRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetAppPackagesRequest request, CancellationToken ct)
    {
        var opened = (await apps.ListAsync(ct)).ToDictionary(a => a.Key);
        // 共用主檔不列在可開啟清單：它由使用它的應用程式自動開啟（共用主檔 §4.1）
        var list = new List<AppPackageSummary>();
        foreach (var p in (await packages.ListAsync(ct)).Where(p => !p.Package.Manifest.IsMaster))
        {
            var app = opened.GetValueOrDefault(p.Package.Manifest.Id);
            list.Add(AppResponseBuilder.Summarize(p, app is null ? null : AppMapper.StatusName(app.Status))
                with { Upgrade = app is null ? null : await upgrades.HintAsync(app, ct) });
        }
        return ServiceResult.Success(list);
    }
}

public record GetAppPackageRequest(string Id) : IRequest<ServiceResult>, IDesignerRequest, ISystemAdminRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

public class GetAppPackageHandler(AppPackageSource packages, IAppRepository apps) : IRequestHandler<GetAppPackageRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetAppPackageRequest request, CancellationToken ct)
    {
        var source = await packages.FindAsync(request.Id, ct);
        if (source is null) return ServiceResult.NotFound(AppMessages.PackageNotFound);
        var app = await apps.GetByKeyAsync(request.Id, ct);
        return ServiceResult.Success(AppResponseBuilder.Summarize(source, app is null ? null : AppMapper.StatusName(app.Status)));
    }
}

public record GetAppsRequest : IRequest<ServiceResult>, IDesignerRequest, ISystemAdminRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

public class GetAppsHandler(IAppRepository apps, AppResponseBuilder builder) : IRequestHandler<GetAppsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetAppsRequest request, CancellationToken ct)
    {
        var result = new List<AppResponse>();
        foreach (var app in await apps.ListAsync(ct)) result.Add(await builder.BuildAsync(app, withDependents: false, null, ct));
        return ServiceResult.Success(result);
    }
}

public record GetAppRequest(string Key) : IRequest<ServiceResult>, IDesignerRequest, ISystemAdminRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

public class GetAppHandler(IAppRepository apps, AppResponseBuilder builder, AppUpgradePreviewer upgrades, IntegrationReconciler integrations)
    : IRequestHandler<GetAppRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetAppRequest request, CancellationToken ct)
    {
        var app = await apps.GetByKeyAsync(request.Key, ct);
        if (app is null) return ServiceResult.NotFound(AppMessages.NotFound);
        var response = await builder.BuildAsync(app, withDependents: true, null, ct);
        // 放在這裡不放 AppResponseBuilder：清單等其他入口用不到，也不該多一條走得到記錄的相依（vg1 VG-01）
        var notices = await integrations.NoticesAsync(app, ct);
        return ServiceResult.Success(response with
        {
            Upgrade = await upgrades.HintAsync(app, ct),
            Integrations = [.. response.Integrations.Select(i => notices.TryGetValue(i.Code, out var lines) ? i with { Notices = lines } : i)]
        });
    }
}

/// <summary>升級預覽（套件更新設計 §8.1，唯讀）：會列出客戶現在的權限與群組對應，所以比開啟預覽嚴，要系統管理員加設計器 Read（§12）。</summary>
public record PreviewAppUpgradeRequest(string Key, UpgradeBody Body) : IRequest<ServiceResult>, IDesignerRequest, ISystemAdminRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

public class PreviewAppUpgradeHandler(AppUpgradePreviewer upgrades, IRecordReadSnapshot snapshot) : IRequestHandler<PreviewAppUpgradeRequest, ServiceResult>
{
    // 唯讀快照（同調整群組對應的預覽，#385）：讀到同一個時間點，模組定義也只讀一次
    public Task<ServiceResult> Handle(PreviewAppUpgradeRequest request, CancellationToken ct) =>
        snapshot.RunAsync(() => upgrades.PreviewAsync(request.Key, request.Body, ct), ct);
}

/// <summary>預覽：做開啟的所有前置檢查但不寫入。要系統管理員加設計器 Read。</summary>
public record PreviewOpenAppRequest(string PackageId, OpenAppBody Body) : IRequest<ServiceResult>, IDesignerRequest, ISystemAdminRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

public class PreviewOpenAppHandler(AppOpenPlanner planner, IRecordReadSnapshot snapshot) : IRequestHandler<PreviewOpenAppRequest, ServiceResult>
{
    public Task<ServiceResult> Handle(PreviewOpenAppRequest request, CancellationToken ct) => snapshot.RunAsync(async () =>
    {
        var plan = await planner.PlanAsync(request.PackageId, request.Body, ct);
        if (plan.Failure is { } failure) return failure;
        if (!plan.Preview.CanOpen) return ServiceResult.Success(plan.Preview);
        var (notApplied, hides) = await planner.MasterNotAppliedAsync(plan, request.Body, ct);
        return ServiceResult.Success(plan.Preview with { MasterNotApplied = notApplied, Warnings = [.. plan.Preview.Warnings, .. hides] });
    }, ct);
}

/// <summary>匯出結果：檔案本身保持乾淨。下載回應只在標頭放警告筆數，完整內容由控制器的 export/warnings 端點回（<see cref="AppExportWarnings"/>）。</summary>
public record AppExportResult(ExportFile File, AppExportWarnings Notes);

/// <summary>
/// <see cref="Warnings"/> 是全部警告（表達不了而略過的項目、補值的名稱）；<see cref="NameFills"/> 是補了繁中的名稱依種類分組；
/// <see cref="OtherWarnings"/> 是補值以外的警告，畫面和分組清單分開列（#191）。
/// </summary>
public record AppExportWarnings(
    IReadOnlyList<string> Warnings, IReadOnlyList<AppExportNameFill.Group> NameFills, IReadOnlyList<string> OtherWarnings);

/// <summary>由目前的成員模組重新產生套件檔；成功時 Data 是 AppExportResult。</summary>
public record ExportAppRequest(string Key) : IRequest<ServiceResult>, IDesignerRequest, ISystemAdminRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

public class ExportAppHandler(IAppRepository apps, AppExporter exporter) : IRequestHandler<ExportAppRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ExportAppRequest request, CancellationToken ct)
    {
        var app = await apps.GetByKeyAsync(request.Key, ct);
        if (app is null) return ServiceResult.NotFound(AppMessages.NotFound);
        var raw = await exporter.ExportAsync(app, ct);
        // 有狀態的可修改群組是空清單：匯出的檔案無法再開啟，整份拒絕並列出要先重選群組的狀態（gr1 P2-02）
        if (raw.EmptyEditGroups.Count > 0)
            return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["workflows"] = [.. raw.EmptyEditGroups] });
        var exported = exporter.FillNames(raw);
        if (exported.Errors.Count > 0) return ServiceResult.ConflictWith(exported.Errors[0], new { errors = exported.Errors });
        return ServiceResult.Success(new AppExportResult(new ExportFile(
            $"{app.Key}.app.json", "application/json", JsonSerializer.SerializeToUtf8Bytes(exported.Package, TemplateJson.Options)),
            new AppExportWarnings(exported.Warnings, exported.NameFills, raw.Warnings)));
    }
}
