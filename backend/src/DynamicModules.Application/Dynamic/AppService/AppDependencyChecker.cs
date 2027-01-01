using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>跨應用程式的相依：開啟與重新開啟時檢查「我需要的在不在」，關閉與刪除時查「誰需要我」。</summary>
public sealed class AppDependencyChecker(IAppRepository apps, IModuleRepository modules, ReferenceProviderRegistry providers)
{
    public sealed record RequirementResult(IReadOnlyList<MissingDependency> Missing, IReadOnlyDictionary<string, string> ExternalModuleKeys);

    /// <summary>
    /// requires.apps 的每一項都要：應用程式已開啟、模組還在、模組 Active。通過時 ExternalModuleKeys 是
    /// 「應用程式 id/模組代號」→ 實際 Module.Key。requires.entities 要有對應的 IReferenceProvider。
    /// 沒有「先建、之後再補」的懸空參照。
    /// </summary>
    public async Task<RequirementResult> CheckRequirementsAsync(AppRequires requires, CancellationToken ct)
    {
        var missing = new List<MissingDependency>();
        var keys = new Dictionary<string, string>();
        foreach (var req in requires.Apps)
        {
            var app = await apps.GetByKeyAsync(req.Id, ct);
            if (app is null) { missing.Add(new("app", req.Id, null, null, "notInstalled")); continue; }
            if (app.Status == AppStatus.Closed) { missing.Add(new("app", req.Id, null, null, "closed")); continue; }
            if (app.Kind == AppKind.Template) { missing.Add(new("app", req.Id, null, null, "isTemplate")); continue; }
            foreach (var code in req.Modules)
            {
                var member = app.Modules.FirstOrDefault(m => m.Code == code);
                if (member is null) { missing.Add(new("app", req.Id, code, null, "moduleMissing")); continue; }
                var module = await modules.GetByIdAsync(member.ModuleId, includeChildren: false, ct);
                if (module is null) missing.Add(new("app", req.Id, code, null, "moduleMissing"));
                else if (module.Status != ModuleStatus.Active) missing.Add(new("app", req.Id, code, null, "moduleNotActive"));
                else keys[$"{req.Id}/{code}"] = module.Key;
            }
        }
        foreach (var entity in requires.Entities)
            if (providers.Get(entity) is null) missing.Add(new("entity", null, null, entity, "entityMissing"));
        return new RequirementResult(missing, keys);
    }

    public sealed record DependentsResult(IReadOnlyList<App> Apps, IReadOnlyList<string> UnaffiliatedReferrers);

    /// <summary>
    /// 誰依賴 <paramref name="target"/>：開啟中的其他應用程式，宣告了它（requires.apps），或有開啟狀態欄位的參照指向它的成員模組。
    /// 不屬於任何應用程式的模組若有欄位參照它，列在 UnaffiliatedReferrers（只警告，不擋）。
    /// <paramref name="forClose"/>：關閉用。整合新增的參照欄位不算依賴（可選相依，夥伴關閉不該連帶關閉擁有者）；刪除不排除，整合欄位是真的參照。
    /// </summary>
    /// <param name="integrationFields">刪除時：掛在 target 上的整合欄位（由整合卸除判斷，s2e §4.15），不算向內參照；null 時沿用原規則。</param>
    public async Task<DependentsResult> DependentsOfAsync(App target, CancellationToken ct, bool forClose = false, IReadOnlySet<long>? integrationFields = null)
    {
        var all = await apps.ListAsync(ct);
        integrationFields ??= forClose
            // 登記讀不出來的整合（#578）認不出哪些欄位是它的，照一般參照算依賴：關閉要連帶，不會默默放行
            ? (await apps.ListIntegrationsAsync(ct)).SelectMany(r => Integrations.IntegrationRegistry.Items(r)?.Fields ?? []).Select(f => f.FieldId).ToHashSet()
            : new HashSet<long>();
        // 目標自己貢獻到主檔上的欄位（對照列含 /）不算入向參照：關閉時它們凍結、刪除時一起清除，不能讓主檔變成依賴者（共用主檔 §7）
        var ownContributions = (await apps.GetBindingsAsync(target.Id, ct)).Fields.Where(x => x.Key.Contains('/')).Select(x => x.Value).ToHashSet();
        var appOfModule = all.SelectMany(a => a.Modules.Select(m => (m.ModuleId, App: a))).ToDictionary(x => x.ModuleId, x => x.App);
        var dependents = new Dictionary<string, App>();
        foreach (var other in all.Where(a => a.Key != target.Key && a.Status == AppStatus.Open))
            if (other.Requires.Apps.Any(r => r.Id == target.Key)) dependents[other.Key] = other;

        var unaffiliated = new HashSet<string>();
        // 所有成員一次查完（#613）：逐個模組查的話，詳細頁的查詢次數跟著成員數增加
        var memberIds = target.Modules.Select(m => m.ModuleId).ToHashSet();
        var memberKeys = (await modules.ListAsync(ct)).Where(m => memberIds.Contains(m.Id)).Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (source, field) in await modules.ListIncomingReferenceFieldsAsync(memberKeys, ct))
        {
            if (integrationFields.Contains(field.Id) || ownContributions.Contains(field.Id)) continue;
            if (!appOfModule.TryGetValue(source.Id, out var owner)) unaffiliated.Add(source.Key);
            else if (owner.Key != target.Key && owner.Status == AppStatus.Open) dependents[owner.Key] = owner;
        }
        return new DependentsResult(dependents.Values.OrderBy(a => a.Key, StringComparer.Ordinal).ToList(), unaffiliated.Order().ToList());
    }

    /// <summary>連帶關閉用：<paramref name="target"/> 加上遞移的依賴者，依賴者在前。</summary>
    public async Task<IReadOnlyList<App>> CascadeOrderAsync(App target, CancellationToken ct)
    {
        var order = new List<App>();
        var visited = new HashSet<string> { target.Key };
        async Task VisitAsync(App app)
        {
            foreach (var dependent in (await DependentsOfAsync(app, ct, forClose: true)).Apps.Where(d => visited.Add(d.Key)))
                await VisitAsync(dependent);
            order.Add(app);
        }
        await VisitAsync(target);
        return order;
    }
}
