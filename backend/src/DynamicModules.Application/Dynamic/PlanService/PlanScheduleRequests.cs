using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 「計畫」設定頁的一個計畫（s4p 設計 §8.5）。<see cref="Schedulable"/> 是 false 時套件沒有宣告排程，只能手動執行；
/// <see cref="ClosedByChange"/> 表示因為計畫內容變更而自動關閉；<see cref="RanToday"/> 是今天的排程已經跑過（成功或失敗都算，手動執行不算）。
/// </summary>
public sealed record PlanSettingResponse(
    string Key, string AppName, string Name, string? Action, bool AppOpen, string? ModuleKey, string? ModuleName, bool Schedulable, bool Active, string? Time, string? DefaultTime,
    string? RunAsUserId, string? RunAsName, bool RunAsInactive, bool ClosedByChange, DateOnly? LastRunDate, string? LastResult, bool RanToday, string? RowVersion);

/// <summary>全部已安裝的計畫與排程設定，附可以指定成執行身分的使用者（啟用中的）。</summary>
public sealed record PlanSettingsResponse(IReadOnlyList<PlanSettingResponse> Plans, IReadOnlyList<PlanRunAsOption> Users);

public sealed record PlanRunAsOption(string UserId, string Name);

/// <summary>執行身分等於借用那個人的權限，所以看與改都限系統管理員，不開放給只有設計權限的人。</summary>
public sealed record ListPlanSettingsRequest : IRequest<ServiceResult>, ISystemAdminRequest;

/// <param name="Time">HH:mm；空白用套件的出廠時間。</param>
/// <param name="RowVersion">讀到的版本，原樣送回；從沒設定過、也沒有夥伴產出時是 null。</param>
public sealed record PlanScheduleBody(bool Active, string? Time, string? RunAsUserId, string? RowVersion);

public sealed record SavePlanScheduleRequest(string Key, PlanScheduleBody Body)
    : IRequest<ServiceResult>, ITransactionalRequest, ISystemAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("plan.schedule", AuditTargets.Plan, Key);
}

/// <summary>排程時間的寫法（技術限制：一天一次、到分鐘）。</summary>
public static class PlanTime
{
    public static bool TryParse(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    /// <summary>實際會用的時間：客戶設定的，沒設就用套件的出廠時間。</summary>
    public static TimeOnly? Effective(PlanSetting? setting, AppPlan decl) => TryParse(setting?.Time ?? decl.Schedule?.Time, out var at) ? at : null;
}

public sealed class PlanSettingHandlers(
    PlanCatalog catalog, IPlanRepository plans, IAppRepository apps, IModuleRepository modules, IPermissionRepository permissions, IBusinessTime time, IUnitOfWork uow, AuditContext audit,
    RequestLocale locale)
    : IRequestHandler<ListPlanSettingsRequest, ServiceResult>, IRequestHandler<SavePlanScheduleRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ListPlanSettingsRequest request, CancellationToken ct) => ServiceResult.Success(await ListAsync(ct));

    public async Task<ServiceResult> Handle(SavePlanScheduleRequest request, CancellationToken ct)
    {
        var body = request.Body;
        if ((await catalog.DeclaredAsync(ct)).FirstOrDefault(p => p.Key == request.Key) is not { Decl: { } decl } found)
            return ServiceResult.NotFound(MessageRef.Of(MessageText.PlanNotFound));
        if (decl.Schedule is null) return ServiceResult.Conflict(MessageRef.Of(MessageText.PlanNotSchedulable), MessageText.PlanNotSchedulable);
        var setting = await plans.GetSettingAsync(request.Key, ct);
        var all = await apps.ListAsync(ct);
        if (VersionOf(setting, found.App, decl, all) != body.RowVersion) return ServiceResult.Stale();   // 先比版本、再驗欄位（#601）
        var at = string.IsNullOrWhiteSpace(body.Time) ? null : body.Time.Trim();
        if (at is not null && !PlanTime.TryParse(at, out _)) return ServiceResult.Invalid("time", MessageRef.Of(MessageText.PlanTimeInvalid), MessageText.PlanTimeInvalid);
        var runAs = string.IsNullOrWhiteSpace(body.RunAsUserId) ? null : body.RunAsUserId;
        if (body.Active && runAs is null) return ServiceResult.Invalid("runAsUserId", MessageRef.Of(MessageText.PlanRunAsRequired), MessageText.PlanRunAsRequired);
        if (runAs is not null && (body.Active || runAs != setting?.RunAsUserId))
        {
            var user = (await permissions.ListUsersAsync(ct)).FirstOrDefault(u => u.UserId == runAs);
            if (user is null) return ServiceResult.Invalid("runAsUserId", MessageRef.Of(MessageText.PlanRunAsRequired), MessageText.PlanRunAsRequired);
            if (!user.IsActive) return ServiceResult.Invalid("runAsUserId", MessageRef.Of(MessageText.PlanRunAsInactive, user.DisplayName), MessageText.PlanRunAsInactive);
        }
        var old = setting is null ? null : new { setting.Active, setting.Time, setting.RunAsUserId };
        if (setting is null) plans.AddSetting(setting = new PlanSetting { PlanKey = request.Key, AppId = found.App.Id });
        (setting.Active, setting.Time, setting.RunAsUserId) = (body.Active, at, runAs);
        if (body.Active)
        {
            // 開啟＝同意現在這份計畫：記下指紋，之後範圍改了就自動關閉（U-35）
            setting.Fingerprint = PlanFingerprint.Of(found.App, decl, all);
            setting.ClosedByChange = false;
        }
        setting.TouchRowVersion();
        audit.Target(request.Key, decl.Name.Resolve(locale.SystemDefault));
        audit.Detail("before", old);
        audit.Detail("after", new { setting.Active, setting.Time, setting.RunAsUserId });
        await uow.CommitAsync(ct);
        return ServiceResult.Success((await ListAsync(ct)).Plans.First(p => p.Key == request.Key));
    }

    /// <summary>設定頁看到的版本：另含夥伴加的產出，夥伴改了範圍，開著的舊頁面就不能直接存回（D-118）。</summary>
    private static string? VersionOf(PlanSetting? setting, App app, AppPlan decl, IReadOnlyList<App> all) =>
        decl.Schedule is not null && PlanFingerprint.Partners(app, decl, all) is { } partners ? $"{setting?.RowVersion}.{partners[..12]}" : setting?.RowVersion;

    private async Task<PlanSettingsResponse> ListAsync(CancellationToken ct)
    {
        var all = await apps.ListAsync(ct);
        var lc = locale.Current;
        var users = (await permissions.ListUsersAsync(ct)).ToDictionary(u => u.UserId, StringComparer.Ordinal);
        var settings = (await plans.ListSettingsAsync(ct)).ToDictionary(s => s.PlanKey, StringComparer.Ordinal);
        var result = new List<PlanSettingResponse>();
        foreach (var (key, app, decl) in await catalog.DeclaredAsync(ct))
        {
            var s = settings.GetValueOrDefault(key);
            var log = app.Modules.FirstOrDefault(m => m.Code == decl.RunLog.Module) is { } member ? await modules.GetByIdAsync(member.ModuleId, includeChildren: false, ct) : null;
            var runAs = s?.RunAsUserId is { } id ? users.GetValueOrDefault(id) : null;
            result.Add(new PlanSettingResponse(key, app.NameI18n.Resolve(lc), decl.Name.Resolve(lc), decl.Action?.Resolve(lc), app.Status == AppStatus.Open, log?.Key, log?.NameI18n.Resolve(lc),
                decl.Schedule is not null, s?.Active ?? false, s?.Time, decl.Schedule?.Time, s?.RunAsUserId, runAs?.DisplayName ?? s?.RunAsUserId,
                s?.RunAsUserId is not null && runAs is not { IsActive: true }, s?.ClosedByChange ?? false, s?.LastRunDate, s?.LastResult, s?.LastRunDate >= time.Today, VersionOf(s, app, decl, all)));
        }
        return new PlanSettingsResponse(result, users.Values.Where(u => u.IsActive).OrderBy(u => u.DisplayName, StringComparer.Ordinal).ThenBy(u => u.UserId, StringComparer.Ordinal)
            .Select(u => new PlanRunAsOption(u.UserId, u.DisplayName)).ToList());
    }
}
