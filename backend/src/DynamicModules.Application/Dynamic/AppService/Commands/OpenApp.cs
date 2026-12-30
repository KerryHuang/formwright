using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AccountService.Commands.CreateGroup;
using DynamicModules.Application.Dynamic.AccountService.Data;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.GroupMap;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Commands.InstantiateTemplate;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.AppService.Commands;

/// <summary>開啟、關閉、重新開啟、刪除都要設計器對應動作軸加系統管理員：開啟會替群組授權，不該再放大「設計器權限能替自己提權」的風險。</summary>
public record OpenAppRequest(string PackageId, OpenAppBody Body)
    : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, ISystemAdminRequest, IPermissionAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("app.open", AuditTargets.App, PackageId);
    public PermissionAction RequiredDesignerAction => PermissionAction.Add;
}

public class OpenAppHandler(AppOpener opener) : IRequestHandler<OpenAppRequest, ServiceResult>
{
    // 這個 handler 開啟前後都不再用任何實體：先開的主檔存好檔就放掉追蹤（pf1 §8）
    public async Task<ServiceResult> Handle(OpenAppRequest request, CancellationToken ct) =>
        (await opener.OpenAsync(request.PackageId, request.Body, ct, releaseOpenedMasters: true)).Result;

    /// <summary>模組代號依「被本套件內其他模組參照的先啟用」排序；循環時照宣告順序。</summary>
    internal static IReadOnlyList<string> ActivationOrder(AppPackageData package) => AppOpener.ActivationOrder(package);
}

/// <summary>開啟的結果。Ids 是代號到實際 id／鍵的對照（成功才有），給需要依代號找欄位的呼叫端（Demo 產生器）用。</summary>
public sealed record AppOpenOutcome(ServiceResult Result, TemplateIdMap? Ids);

/// <summary>
/// 開啟應用程式的實作，從 <see cref="OpenAppHandler"/> 抽出來，讓 Demo 產生器在已經是系統管理員的交易內直接開啟，
/// 並拿到欄位、選項的對照。呼叫端負責權限檢查（HTTP 路徑由 <see cref="OpenAppRequest"/> 的 pipeline 檢查）。
/// </summary>
public class AppOpener(
    AppOpenPlanner planner, TemplateInstantiator instantiator, ISender sender, IAppRepository apps,
    AppResponseBuilder builder, AppFlowInstaller flows, IUnitOfWork uow, ICurrentUser user, IBusinessTime time,
    IntegrationReconciler integrations, ISharedMasterRepository shared, IModuleRepository modules, IPermissionRepository permissions,
    MasterSymbols symbols, MasterSeedRecords seedRecords, MasterGrants grants, MasterLifecycle lifecycle, ContributionOrphans orphans, RequestLocale requestLocale,
    AppPackageSource packages, MasterFieldRestrictions restrictions, IMessageCatalog messages, AppPeriodLockInstaller periodLocks,
    AnnotationChangeContext annotationChanges, AnnotationEligibility annotationEligibility, RetiredFieldGuard retired,
    PlanService.PlanInstaller plans, GroupMapPlanner groupMaps)
{
    /// <param name="releaseOpenedMasters">
    /// 自動開啟的共用主檔存好檔後放掉追蹤中的實體（<see cref="IUnitOfWork.DiscardIfSaved"/>），之後開本套件時每次存檔要偵測的實體少很多（pf1 §8）。
    /// 只有確定開啟前拿到的實體之後不再修改的呼叫端才傳 true（<see cref="OpenAppHandler"/>、Demo 產生器）；預設照舊全部留著。
    /// </param>
    public async Task<AppOpenOutcome> OpenAsync(string packageId, OpenAppBody body, CancellationToken ct, bool releaseOpenedMasters = false)
    {
        TemplateIdMap? ids = null;
        var result = await GuardedAsync(() => OpenCoreAsync(packageId, body, asMaster: false, i => ids = i, ct, releaseOpenedMasters: releaseOpenedMasters), ct);
        return new AppOpenOutcome(result, result.IsSuccess ? ids : null);
    }

    /// <summary>
    /// 內部入口（套件更新設計 §11.1，只給 Demo 產生器用、HTTP 不開）：開啟一份給定的內建套件文字，走同一條讀取、規劃、開啟的路徑，
    /// 基準存這份文字。Demo 用它開由目錄版推導出的舊版，示範升級預覽；共用主檔的文字也收（<paramref name="asMaster"/> 為 true，
    /// 要在使用它的應用程式之前開，之後的應用程式直接綁定，§9.6.5 pkg1d2）。
    /// </summary>
    /// <param name="releaseOpenedMasters">同 <see cref="OpenAsync"/>。</param>
    public async Task<AppOpenOutcome> OpenTextAsync(string packageJson, OpenAppBody body, CancellationToken ct, bool asMaster = false,
        bool releaseOpenedMasters = false)
    {
        var (package, errors) = await packages.ReadAsync(packageJson, ct);
        if (package is null) return new AppOpenOutcome(ServiceResult.Invalid(new Dictionary<string, string[]> { ["package"] = [.. errors] }), null);
        TemplateIdMap? ids = null;
        var result = await GuardedAsync(() => OpenCoreAsync(package.Manifest.Id, body, asMaster, i => ids = i, ct,
            new SourcedPackage(package, AppPackageSource.BuiltIn, packageJson), releaseOpenedMasters), ct);
        return new AppOpenOutcome(result, result.IsSuccess ? ids : null);
    }

    /// <summary>
    /// 入帳後仍可補的資格守衛（fl1 §4.3）與退役欄位檢查（審查 P1-06）在開啟中途不判、開完判一次：套件先勾欄位、後停用引用它的公式（標 active: false）。
    /// 經開啟請求或 Demo 產生請求時外層交易在，失敗整筆回滾；沒有外層交易、直接呼叫這裡時（測試直接跑 DemoStructure），
    /// 中途的設計請求都是最外層，Defer 讓它們不在中途判（I-09，見 <see cref="AnnotationChangeContext.Defer"/>）。
    /// </summary>
    private async Task<ServiceResult> GuardedAsync(Func<Task<ServiceResult>> open, CancellationToken ct)
    {
        ServiceResult result;
        using (annotationChanges.Defer()) result = await open();
        if (!result.IsSuccess || annotationChanges.Deferred) return result;
        return await retired.RejectAsync(ct) ?? await AnnotationGuard.RejectAsync(uow, annotationEligibility, annotationChanges, ct) ?? result;
    }

    private async Task<ServiceResult> OpenCoreAsync(string packageId, OpenAppBody body, bool asMaster, Action<TemplateIdMap> onIds, CancellationToken ct,
        SourcedPackage? given = null, bool releaseOpenedMasters = false)
    {
        // 套件內容只要求繁中，不跟政策 locale.requiredText（判斷 12）
        using var packageText = PackageTextScope.Begin();
        // 建立群組與流程用的語系：沒給用請求語系、給了停用或不認得的用預設語系（D4）
        var lc = requestLocale.For(body.Locale);
        var plan = await planner.PlanAsync(packageId, body, ct, asMaster, given);
        if (plan.Failure is { } failure) return failure;
        var preview = plan.Preview;
        if (preview.Errors.Count > 0)
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["package"] = [.. preview.Errors] });
        if (!preview.CanOpen) return ServiceResult.ConflictWith("無法開啟積木包", preview);

        var package = plan.Source!.Package;
        var warnings = new List<string>(preview.Warnings);

        // 共用主檔（§7）：依相依順序，不存在的自動開啟、已關閉的重新開啟、已開啟的直接綁定；全部在同一個交易內
        var masters = new Dictionary<string, App>();
        var openedNow = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in plan.MasterOrder)
        {
            var master = await apps.GetByKeyAsync(id, ct);
            if (master is null)
            {
                openedNow.Add(id);
                var opened = await OpenCoreAsync(id, new OpenAppBody(null, null, body.Masters.GetValueOrDefault(id), body.Locale, body.Masters),
                    asMaster: true, _ => { }, ct);
                if (!opened.IsSuccess) return opened;
                if (opened.Data is AppResponse r) warnings.AddRange(r.Warnings.Select(w => messages.Get(requestLocale.Current, MessageText.AppMasterWarning, id, w)));
                // 主檔已整個存好；這裡之後只用先前主檔的 Id、Key 與模組清單，不改它們。有未存的修改就不放（不丟資料）
                if (releaseOpenedMasters) uow.DiscardIfSaved();
                master = (await apps.GetByKeyAsync(id, ct))!;
            }
            else if (master.Status == AppStatus.Closed)
            {
                await lifecycle.SetStatusAsync(master, AppStatus.Open, ct);
                await uow.CommitAsync(ct);
            }
            masters[id] = master;
        }
        var direct = package.Manifest.Requires.Masters.Select(r => masters[r.Id]).ToList();
        var seeds = await symbols.SeedsAsync(direct, ct);
        // 貢獻：同一個應用程式重開時接回它留下的孤兒；型別不同的舊孤兒列刪掉（§7 刪除第 6 點）
        var matched = await orphans.MatchAsync(package, ct);
        var contributions = matched.Inputs;
        warnings.AddRange(matched.Warnings.Where(w => !warnings.Contains(w)));
        foreach (var orphan in matched.Consumed.Concat(matched.Stale)) shared.RemoveOrphan(orphan);

        // 群組：map 用既有的、create 建新的（Key 由 CreateGroup 自動產生）、skip 與未列出的一律不給權限
        var groupIds = new Dictionary<string, long>(plan.MappedGroups);
        foreach (var (code, entry) in body.GroupMap.Where(kv => kv.Value.Mode == "create"))
        {
            var name = package.Groups.First(g => g.Code == code).Name.Resolve(lc);
            var created = await sender.Send(new CreateGroupRequest(name, lc.Locale), ct);
            if (!created.IsSuccess) return created;
            groupIds[code] = ((AdminGroupResponse)created.Data!).Id;
        }

        var overrides = package.Modules.ToDictionary(m => m.Code,
            m => new InstantiateModuleInput(m.Code, plan.FinalKeys[m.Code], null));
        var external = new Dictionary<string, string>(plan.ExternalModuleKeys);
        foreach (var (symbol, module) in seeds.Modules) external[symbol] = module.Key;
        var instantiated = await instantiator.InstantiateAsync(AppPackageAdapter.ToTemplate(package), overrides,
            body.ExcludeFields.ToHashSet(), ct,
            new AppInstantiation(groupIds, external, package.FieldAccess, package.OptionScopes, seeds, contributions));
        if (!instantiated.IsSuccess) return instantiated;
        var result = (InstantiateTemplateResponse)instantiated.Data!;
        onIds(result.Ids!);
        warnings.AddRange(result.Warnings);

        // 啟用：被參照的先啟用。套件的模組開啟後直接是 Active，沒有開了但還是草稿的中間狀態；
        // 啟用必須排在建立檢視之後（建立檢視在實例化的步驟 9）
        foreach (var code in ActivationOrder(package))
        {
            var module = result.Modules.First(m => m.Code == code);
            var activated = await sender.Send(new ActivateModuleRequest(module.Key), ct);
            if (!activated.IsSuccess) return activated;
        }

        // 單據能力：狀態機、轉換、報表（群組代號用上面解析好的 id）
        var installed = await flows.InstallAsync(package, result.Ids!, groupIds, lc, ct);
        if (installed.Failure is { } flowFailure) return flowFailure;
        warnings.AddRange(installed.Warnings);

        var app = new App
        {
            Key = package.Manifest.Id, Kind = package.Manifest.IsMaster ? AppKind.Master : package.Manifest.IsTemplate ? AppKind.Template : AppKind.App,
            NameI18n = package.Manifest.Name, Icon = package.Manifest.Icon,
            PackageVersion = package.Manifest.Version, FormatVersion = package.FormatVersion, Source = plan.Source.Source,
            Status = AppStatus.Open, Requires = AppOpenPlanner.RequiresOf(package),
            Modules = result.Modules.Select(m => new AppModule { Code = m.Code, ModuleId = m.Id }).ToList(),
            Reports = installed.Reports,
            IntegrationsJson = package.Integrations.Count == 0 ? null : IntegrationDeclarations.ToJson(package.Integrations),
            FeedsJson = DataFeedService.FeedDeclarations.ToJson(package.Feeds),
            StructuresJson = StructureService.StructureDeclarations.ToJson(package.Structures)
        };
        app.TouchRowVersion();
        app.StampCreated(user.UserId, time.Now);
        apps.Add(app);
        await uow.CommitAsync(ct);
        if (await flows.InstallTaskRulesAsync(package, result.Ids!, app.Id, warnings, ct) is { } ruleFailure) return ruleFailure;

        // 代號對照（整合靠它解析夥伴的符號，匯出靠它保留原始代號）與整合的執行狀態；內建套件的整合預設啟用，匯入的要管理員逐一啟用。
        // 主檔的符號只是借來解析的（在主檔名下），不寫進本應用程式；貢獻的對照名稱含 /，記在本應用程式名下（§8）
        var ids2 = result.Ids!;
        apps.AddBindings(
            ids2.FieldIds.Where(x => !seeds.Fields.ContainsKey(x.Key)).Select(x => new AppField { AppId = app.Id, Name = x.Key, FieldId = x.Value }),
            ids2.OptionIds.Where(x => !seeds.Options.ContainsKey(x.Key)).Select(x => new AppOption { AppId = app.Id, Name = x.Key, OptionId = x.Value }),
            ids2.BlockIds.Select(x => new AppBlock { AppId = app.Id, Name = x.Key, BlockId = x.Value }));
        foreach (var g in package.Integrations)
            apps.AddIntegration(new AppIntegration
            {
                AppId = app.Id, Code = g.Code, Enabled = plan.Source.Source == "builtIn",
                Status = plan.Source.Source == "builtIn" ? IntegrationStatus.Waiting : IntegrationStatus.Disabled
            });
        foreach (var r in package.Manifest.Requires.Masters)
            shared.AddUse(new AppMasterUse { AppId = app.Id, MasterAppId = masters[r.Id].Id });
        // 範本開啟後屬於客戶，不提供更新，所以不寫升級基準
        if (app.Kind != AppKind.Template) apps.AddBaseline(BaselineOf(app.Id, plan.Source, groupIds, body.ExcludeFields));
        await uow.CommitAsync(ct);
        // 期間鎖定組（格式 25）：鎖定日空白，群組用上面解析好的 id
        await periodLocks.InstallAsync(app, package.PeriodLocks, groupIds, ct);
        // 同積木包的履約來源（格式 32，s3c K-04）
        if (package.TraceTotals is { Count: > 0 }) await integrations.SyncPackageTraceTotalsAsync(app, package.TraceTotals, ct);
        // 計畫（格式 41，s4p4 K-06）：代號對照已寫好，才解析得出紀錄模組與來源
        warnings.AddRange(await plans.SyncAsync(app, package, ct));

        var (grantFailure, notApplied) = await RecordGrantsAsync(package, app, result, contributions, ids2, groupIds, openedNow, ct);
        if (grantFailure is not null) return grantFailure;
        foreach (var moduleId in contributions.Select(c => seeds.Modules[c.Prefix].Id).Distinct())
            await lifecycle.ResequenceBlocksAsync(moduleId, ct);
        await uow.CommitAsync(ct);
        if (!asMaster) await lifecycle.RecomputeAsync(ct);
        // 出廠記錄（s2g1 C-17；應用程式積木包 s3c1 K-12）：走到這裡就是第一次開啟（App 表原本沒有它的列，計畫 P-03；
        // 關閉後重新開啟走 CloseReopenApp，不經這裡，不重建）；綁定與檢查都已寫好
        if (await seedRecords.CreateAsync(app, package, ct) is { } seedFailure) return seedFailure;

        // 調和要在自己的 SaveChanges 之後（回滾會清掉 change tracker）；整合失敗只回報，不讓開啟失敗
        if (package.Integrations.Count > 0 || (await apps.ListIntegrationsAsync(ct)).Count > 0)
            warnings.AddRange(await integrations.ReconcileAsync(ct));
        return ServiceResult.Created(await builder.BuildAsync(app, withDependents: false, warnings, ct) with
        {
            ApprovalSubstitutions = installed.ApprovalSubstitutions, MasterNotApplied = notApplied
        });
    }

    /// <summary>
    /// 升級的基準（套件更新設計 §5）：原文、群組對應（套件的每個群組代號；skip 與沒列出的記 null）、開啟時排除的欄位。
    /// HTTP 開啟、自動開啟的共用主檔、Demo 產生器都走這裡，不必各寫一次（§5.4）。
    /// </summary>
    private AppBaseline BaselineOf(long appId, SourcedPackage source, IReadOnlyDictionary<string, long> groupIds, IEnumerable<string> excluded) => new()
    {
        AppId = appId,
        PackageJson = source.Original ?? throw new InvalidOperationException($"套件 {source.Package.Manifest.Id} 沒有原文，無法寫入升級基準"),
        GroupMapJson = JsonSerializer.Serialize(source.Package.Groups.OrderBy(g => g.Code, StringComparer.Ordinal)
            .ToDictionary(g => g.Code, g => groupIds.TryGetValue(g.Code, out var id) ? id : (long?)null)),
        ExcludedFieldsJson = JsonSerializer.Serialize(excluded.Distinct().Order(StringComparer.Ordinal)),
        CapturedTime = time.Now
    };

    /// <summary>
    /// 權限來源記錄（§6）：主檔自己的模組權限記成 master 來源，貢獻的 permissions 記成 app 來源；之後由重算寫出有效值。
    /// 貢獻欄位標「限定可見」，替貢獻者映射到的群組寫可見列；貢獻的 fieldAccess 照一般欄位例外寫入。
    /// 會讓成員失去原本的權限、或得到套件沒給的，不寫並列在 NotApplied（#570，<see cref="GroupMapPlanner.PlanMastersAsync"/>）。
    /// </summary>
    /// <param name="openedNow">這次才一起開啟的主檔：沒有人原本就有權限，照套件給。</param>
    private async Task<(ServiceResult? Failure, List<MasterNotApplied> NotApplied)> RecordGrantsAsync(
        AppPackageData package, App app, InstantiateTemplateResponse result, IReadOnlyList<ContributionInput> contributions,
        TemplateIdMap ids, IReadOnlyDictionary<string, long> groupIds, IReadOnlySet<string> openedNow, CancellationToken ct)
    {
        // 主檔基本欄位的收緊（pb0）：先解析、驗完全部貢獻再寫任何授權列；解析不到的符號整批 409 unbound，
        // 標題或事件守衛擋下 409（寫到一半才擋，前面加的授權列沒存，寫入許可結束時會丟例外，審查必修 3）
        var onBase = new Dictionary<string, (Module Module, List<(long FieldId, long GroupId, FieldAccess Access)> Declared)>();
        foreach (var c in package.Contributions)
        {
            var input = contributions.First(x => x.Prefix == $"{c.Master}/{c.Module}");
            var own = c.Fields.Select(f => TemplateService.TemplateGraph.Qualify(input.Prefix, f.Code)).ToHashSet(StringComparer.Ordinal);
            var access = c.FieldAccess.Where(a => !own.Contains(a.Field)).ToList();
            if (access.Count == 0) continue;
            if (access.Any(a => !ids.FieldIds.ContainsKey(a.Field)))
                return (ServiceResult.ConflictWith("無法開啟積木包", new
                {
                    unbound = access.Where(a => !ids.FieldIds.ContainsKey(a.Field)).Select(a => a.Field).Distinct().ToList()
                }), []);
            var module = (await modules.GetByKeyAsync(input.ModuleKey, includeChildren: true, ct))!;
            var declared = access.Where(a => groupIds.ContainsKey(a.Group)).Select(a => (ids.FieldIds[a.Field], groupIds[a.Group], a.Access)).ToList();
            if (await restrictions.CheckAsync(module, declared, ct) is { } error) return (ServiceResult.Conflict(error), []);
            onBase[input.Prefix] = (module, declared);
        }

        // 貢獻欄位先標限定可見再比：還沒標的欄位誰都看得到，會算成原本就有
        var inputs = new List<MasterGrantInput>();
        foreach (var c in package.Contributions)
        {
            var input = contributions.First(x => x.Prefix == $"{c.Master}/{c.Module}");
            var module = (await modules.GetByKeyAsync(input.ModuleKey, includeChildren: true, ct))!;
            var own = c.Fields.Select(f => TemplateService.TemplateGraph.Qualify(input.Prefix, f.Code)).ToHashSet(StringComparer.Ordinal);
            var ownIds = own.Select(name => ids.FieldIds[name]).ToHashSet();
            foreach (var field in module.Blocks.SelectMany(b => b.Fields).Where(f => ownIds.Contains(f.Id))) field.VisibilityRestricted = true;
            if (!openedNow.Contains(c.Master))
                inputs.Add(MasterGrantInput.Of(c, module, fresh: true, own, name => ids.FieldIds.TryGetValue(name, out var id) ? id : null, _ => true));
        }
        if (package.Contributions.Count > 0) await uow.CommitAsync(ct);
        var shares = inputs.Count == 0 ? new MasterGrantPlan() : await groupMaps.PlanMastersAsync(app,
            MasterGrantGroup.Of(package.Groups, code => groupIds.TryGetValue(code, out var id) ? id : null, await permissions.ListGroupsAsync(ct)),
            inputs, new HashSet<long>(), ct);

        if (package.Manifest.IsMaster)
            foreach (var m in package.Modules)
            {
                var moduleId = result.Modules.First(x => x.Code == m.Code).Id;
                await grants.GrantAsync(GrantSource.Master, app.Id, moduleId, m.Permissions.Where(p => groupIds.ContainsKey(p.Group))
                    .Select(p => (groupIds[p.Group], p.Privileges, p.Scope ?? DataScope.All)), ct);
            }

        foreach (var c in package.Contributions)
        {
            var input = contributions.First(x => x.Prefix == $"{c.Master}/{c.Module}");
            var module = (await modules.GetByKeyAsync(input.ModuleKey, includeChildren: true, ct))!;
            var mapped = c.Permissions.Where(p => groupIds.TryGetValue(p.Group, out var group) && shares.Gives(module.Id, group)).ToList();
            await grants.GrantAsync(GrantSource.App, app.Id, module.Id, mapped.Select(p => (groupIds[p.Group], p.Privileges, p.Scope ?? DataScope.All)), ct);

            var fieldIds = c.Fields.Select(f => ids.FieldIds[TemplateService.TemplateGraph.Qualify(input.Prefix, f.Code)]).ToHashSet();
            var visibleTo = MasterGrants.ContributionVisibleTo(mapped, g => groupIds.TryGetValue(g, out var id) ? id : null);
            var existing = await shared.ListFieldGrantsAsync(fieldIds, ct);
            foreach (var field in module.Blocks.SelectMany(b => b.Fields).Where(f => fieldIds.Contains(f.Id)))
                foreach (var group in visibleTo.Where(g => !existing.Any(x => x.FieldId == field.Id && x.GroupId == g && x.AppId == app.Id)))
                    shared.AddFieldGrant(new FieldGrant { SourceKind = GrantSource.App, FieldId = field.Id, GroupId = group, AppId = app.Id });
            module.TouchVersion(user.UserId, time.Now);

            // 主檔基本欄位的收緊（pb0）：記成本應用程式的來源，有效值取所有來源最嚴（上面已驗過）
            var ownNames = c.Fields.Select(f => TemplateService.TemplateGraph.Qualify(input.Prefix, f.Code)).ToHashSet(StringComparer.Ordinal);
            if (onBase.TryGetValue(input.Prefix, out var restriction))
            {
                var allowed = restriction.Declared.Select(d => (d.FieldId, d.GroupId, Access: shares.BaseAccess(d.FieldId, d.GroupId, d.Access)))
                    .Where(d => d.Access is not null).Select(d => (d.FieldId, d.GroupId, d.Access!.Value)).ToList();
                if (await restrictions.ApplyAsync(app, module, allowed, ct) is { } restrictionError)
                    return await FailAsync(ServiceResult.Conflict(restrictionError));
                // 兩次替換之間存檔：接回的孤兒欄位有既有欄位權限，第一次替換把它加回成待寫入，第二次不存檔就再加會撞主鍵（審查必修 2）
                await uow.CommitAsync(ct);
            }

            if (c.FieldAccess.Any(a => ownNames.Contains(a.Field)))
            {
                var rows = await permissions.LoadModuleRowsAsync(module, ct);
                var access = rows.FieldPermissions.ToList();
                // 多個套件群組映射到同一個群組時，同一個欄位取最嚴的限制（Hidden 優先於 ReadOnly），不是最後一筆覆蓋（審查必修 8）
                var strictest = c.FieldAccess.Where(a => ownNames.Contains(a.Field) && groupIds.TryGetValue(a.Group, out var group) && shares.Gives(module.Id, group) && ids.FieldIds.ContainsKey(a.Field))
                    .GroupBy(a => (FieldId: ids.FieldIds[a.Field], GroupId: groupIds[a.Group]))
                    .Select(g => new FieldPermission
                    {
                        FieldId = g.Key.FieldId, GroupId = g.Key.GroupId,
                        Access = g.Any(a => a.Access == FieldAccess.Hidden) ? FieldAccess.Hidden : FieldAccess.ReadOnly
                    });
                foreach (var p in strictest)
                {
                    access.RemoveAll(x => x.FieldId == p.FieldId && x.GroupId == p.GroupId);
                    access.Add(p);
                }
                await permissions.ReplaceModuleRowsAsync(module, rows with { FieldPermissions = access }, ct);
            }
        }
        await uow.CommitAsync(ct);
        return (null, shares.Rows);

        // 前面的貢獻已加了授權列：先存檔再回失敗（TransactionBehavior 整筆退回），不然寫入許可結束時有未存的守衛變更會丟例外
        async Task<(ServiceResult?, List<MasterNotApplied>)> FailAsync(ServiceResult failure)
        {
            await uow.CommitAsync(ct);
            return (failure, []);
        }
    }

    /// <summary>模組代號依「被本套件內其他模組參照的先啟用」排序；循環時照宣告順序。</summary>
    internal static IReadOnlyList<string> ActivationOrder(AppPackageData package)
    {
        var codes = package.Modules.Select(m => m.Code).ToList();
        var targets = package.Modules.ToDictionary(m => m.Code, m => m.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Type == FieldType.Reference)
            .Select(f => TemplateGraph.ConfigObject(f.Config, "refTarget"))
            .Where(t => t is not null && TemplateGraph.ConfigString(t.Value, "app") is null
                && TemplateGraph.ConfigString(t.Value, "kind") == "module")
            .Select(t => TemplateGraph.ConfigString(t!.Value, "key")!)
            .Where(k => codes.Contains(k) && k != m.Code).Distinct().ToList());
        var order = new List<string>();
        var visiting = new HashSet<string>();
        void Visit(string code)
        {
            if (order.Contains(code) || !visiting.Add(code)) return;
            foreach (var target in targets[code]) Visit(target);
            order.Add(code);
        }
        foreach (var code in codes) Visit(code);
        return order;
    }
}
