using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Queries.GetTemplates;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>組應用程式與套件的回應；成員模組的現況（key、名稱、狀態）取自目前的 Module，不是套件原文。</summary>
public sealed class AppResponseBuilder(
    IModuleRepository modules, AppDependencyChecker dependencies, IAppRepository apps, IMessageCatalog messages, RequestLocale requestLocale,
    IEventRepository events, IPermissionRepository permissions)
{
    public async Task<AppResponse> BuildAsync(App app, bool withDependents, IEnumerable<string>? warnings, CancellationToken ct)
    {
        var byId = (await modules.ListAsync(ct)).ToDictionary(m => m.Id);
        var members = app.Modules.OrderBy(m => m.Code, StringComparer.Ordinal)
            .Where(m => byId.ContainsKey(m.ModuleId))
            .Select(m => new AppModuleResponse(m.Code, byId[m.ModuleId].Key, m.ModuleId, byId[m.ModuleId].NameI18n,
                byId[m.ModuleId].Status.ToString())).ToList();
        var dependents = new List<string>();
        var referrers = new List<string>();
        if (withDependents)
        {
            var result = await dependencies.DependentsOfAsync(app, ct, forClose: true);
            // 主檔的依賴者另含只貢獻欄位或權限、沒有參照欄位的開啟中積木包；主檔由系統自動關閉，不經這份清單，所以關閉用的相依檢查不變
            var contributors = app.Kind != AppKind.Master ? []
                : (await apps.ListAsync(ct)).Where(a => a.Key != app.Key && a.Status == AppStatus.Open && a.Requires.Masters.Any(r => r.Id == app.Key)).Select(a => a.Key);
            dependents = [.. result.Apps.Select(a => a.Key).Union(contributors).Order(StringComparer.Ordinal)];
            referrers = [.. result.UnaffiliatedReferrers];
        }
        var integrations = new List<IntegrationResponse>();
        var rows = (await apps.ListIntegrationsAsync(ct)).Where(r => r.AppId == app.Id).ToDictionary(r => r.Code);
        if (rows.Count > 0)
        {
            List<App>? appList = null;
            var declared = Integrations.IntegrationRegistry.Readable(app);
            foreach (var d in declared.Where(d => rows.ContainsKey(d.Code)))
            {
                var row = rows[d.Code];
                if (Integrations.IntegrationRegistry.Damage(app, row) is { } damage)
                {
                    integrations.Add(Unreadable(row, d.Name, damage, d));
                    continue;
                }
                var reason = row.Reason;
                // 「夥伴是範本」存的是系統預設語系，回應時依請求語系重組；其他既有原因照存的文字
                if (row.Status == Integrations.IntegrationStatus.Waiting && row.Enabled
                    && Integrations.IntegrationReconciler.TemplatePartner(d, appList ??= await apps.ListAsync(ct)) is { } template)
                    reason = Integrations.IntegrationReconciler.TemplatePartnerReason(messages, template, requestLocale.Current);
                integrations.Add(new IntegrationResponse(d.Code, d.Name, row.Enabled, row.Installed, row.Status, reason,
                    d.OnPartnerClosed ?? "skip", d.With.Select(w => new AppRequirementData(w.Id, w.Modules)).ToList())
                    {
                        CatchUp = withDependents && row.Installed ? await CatchUpAsync(row, ct) : [],
                        NotifyEvents = withDependents && row.Installed ? await NotifyEventsAsync(d, row, ct) : []
                    });
            }
            // 宣告讀不出來的（#578）：名稱與夥伴都在宣告裡，只列得出代號
            foreach (var row in rows.Values.Where(r => declared.All(d => d.Code != r.Code)).OrderBy(r => r.Code, StringComparer.Ordinal))
                integrations.Add(Unreadable(row, new([new(Domain.ValueObjects.I18nText.FallbackLocale, row.Code)]), MessageText.IntegrationDeclarationUnreadable, null));
        }
        return new AppResponse(app.Key, app.NameI18n, app.Icon, app.PackageVersion, app.FormatVersion, app.Source,
            AppMapper.StatusName(app.Status), app.RowVersion, app.Requires, members, dependents, referrers, [.. warnings ?? []], integrations)
        {
            Kind = AppManifest.KindNameOf(app.Kind)
        };
    }

    /// <summary>宣告或登記讀不出來的整合：不論上次調和存了什麼狀態都顯示受阻與原因。</summary>
    private IntegrationResponse Unreadable(AppIntegration row, Domain.ValueObjects.I18nText name, string damage, AppIntegrationDecl? decl) =>
        new(row.Code, name, row.Enabled, row.Installed, Integrations.IntegrationStatus.Blocked, messages.Get(requestLocale.Current, damage),
            decl?.OnPartnerClosed ?? "skip", (decl?.With ?? []).Select(w => new AppRequirementData(w.Id, w.Modules)).ToList());

    private async Task<List<EventService.CatchUp.CatchUpOption>> CatchUpAsync(AppIntegration row, CancellationToken ct)
    {
        var options = new List<EventService.CatchUp.CatchUpOption>();
        foreach (var key in Integrations.IntegrationRegistry.Items(row)?.Events ?? [])
            if (await events.GetByKeyAsync(key, ct) is { Definition.CatchUp: not null } ev)
                options.Add(new EventService.CatchUp.CatchUpOption(ev.Key, ev.NameI18n));
        return options;
    }

    private async Task<List<IntegrationNotifyEvent>> NotifyEventsAsync(AppIntegrationDecl decl, AppIntegration row, CancellationToken ct)
    {
        var result = new List<IntegrationNotifyEvent>();
        if (Integrations.IntegrationRegistry.Items(row) is not { } items) return result;
        List<PermissionGroup>? groups = null;
        foreach (var e in Commands.IntegrationNotify.Declared(decl, items))
        {
            if (await events.GetByKeyAsync(e.Code, ct) is not { } ev || Commands.IntegrationNotify.AmendOf(ev) is not { } amend) continue;
            groups ??= await permissions.ListGroupsAsync(ct);
            result.Add(new IntegrationNotifyEvent(ev.Key, ev.NameI18n,
                groups.Where(g => amend.NotifyGroupIds?.Contains(g.Id) == true).Select(g => new IntegrationNotifyGroup(g.Id, g.NameI18n)).ToList()));
        }
        return result;
    }

    public static AppPackageSummary Summarize(SourcedPackage source, string? status)
    {
        var p = source.Package;
        var template = GetTemplatesHandler.Summarize(AppPackageAdapter.ToTemplate(p), source.Source);
        return new AppPackageSummary(p.Manifest.Id, p.Manifest.Version, p.Manifest.Name, p.Manifest.Description, p.Manifest.Icon,
            p.Manifest.Vendor, source.Source, p.Manifest.Requires, p.Groups, template.Modules, status)
        {
            Kind = p.Manifest.IsTemplate ? AppManifest.TemplateKindName : AppManifest.AppKindName
        };
    }
}
