using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 開啟前的所有檢查（唯讀）。預覽與開啟共用同一份，確保預覽講的就是開啟會遇到的。
/// 任何一項不通過，開啟就整個不做、什麼都不寫。
/// </summary>
public sealed partial class AppOpenPlanner(
    AppPackageSource packages, IAppRepository apps, IModuleRepository modules, IPermissionRepository permissions,
    IAccountRepository accounts, AppDependencyChecker dependencies, IConversionRepository conversions,
    IEventRepository events, ICheckRepository checks, SharedMasters.MasterSymbols symbols, SharedMasters.ContributionOrphans orphans,
    IApprovalFlowRepository approvalFlows, PackageLimitReader limits, Common.RequestLocale requestLocale,
    Common.Localization.IMessageCatalog messages, GroupMap.GroupMapPlanner groupMaps)
{
    [GeneratedRegex(ModuleRules.ModuleKeyPattern)]
    private static partial Regex ModuleKey();

    /// <param name="MasterOrder">要先開啟或綁定的共用主檔 id，被依賴的在前（含經主檔間接需要的）。</param>
    public sealed record Plan(
        ServiceResult? Failure, SourcedPackage? Source, IReadOnlyDictionary<string, string> FinalKeys,
        IReadOnlyDictionary<string, string> ExternalModuleKeys, OpenPreview Preview, IReadOnlyDictionary<string, long> MappedGroups,
        IReadOnlyList<string>? MasterOrder = null)
    {
        public IReadOnlyList<string> MasterOrder { get; init; } = MasterOrder ?? [];
    }

    private static readonly OpenPreview Empty = new([], [], [], [], [], []);

    /// <param name="asMaster">由使用者套件自動開啟主檔時為 true；直接開啟主檔套件一律 409（主檔由使用它的應用程式管理）。</param>
    /// <param name="given">Demo 產生器的內部入口直接給套件（推導的舊版，套件更新設計 §11.1）；HTTP 一律依 id 找。</param>
    public async Task<Plan> PlanAsync(string packageId, OpenAppBody body, CancellationToken ct, bool asMaster = false, SourcedPackage? given = null)
    {
        var source = given ?? await packages.FindAsync(packageId, ct);
        if (source is null) return Fail(ServiceResult.NotFound(AppMessages.PackageNotFound));
        if (source.Package.Manifest.IsMaster && !asMaster) return Fail(ServiceResult.Conflict(AppMessages.MasterManaged));

        var existing = await apps.GetByKeyAsync(source.Package.Manifest.Id, ct);
        if (existing is not null)
            return Fail(ServiceResult.ConflictWith(
                existing.Status == AppStatus.Closed ? AppMessages.AlreadyClosedHint : AppMessages.AlreadyOpen,
                new { key = existing.Key, status = AppMapper.StatusName(existing.Status) }));

        var package = source.Package;
        // 主檔定義：目錄與匯入套件裡的主檔；引用的主檔欄位與選項都要找得到（共用主檔 §4.6）
        var knownMasters = (await packages.ListAsync(ct)).Where(k => k.Package.Manifest.IsMaster)
            .GroupBy(k => k.Package.Manifest.Id).ToDictionary(g => g.Key, g => g.First().Package);
        // 套件本身的錯誤（不看主檔）直接擋；對不上主檔（套件定義或資料庫裡現在的樣子）的引用算 unbound（§4.6、§9 最後一點），
        // 這樣「匯出的主檔少了被刪的基本欄位」和「已開啟的主檔被客戶改過」都回同一種 409
        var validation = AppPackageValidator.Validate(package, new Dictionary<string, AppPackageData>(), await packages.TemplateIdsAsync(ct));
        var warnings = new List<string>(AppPackageValidator.Validate(package, knownMasters).Warnings);
        var errors = validation.ErrorRefs.Select(r => r.Resolve(messages, requestLocale.Current)).ToList();
        // 規則總數（A2）、每條任務數（A1 全系統值）、簽核上限的系統層生效值（J5）、設計上限（A16）：匯入後上限可能被調低，開啟時再檢查一次；
        // 簽核的模組層覆寫值在開啟時由 CreateApprovalFlowRequest 檢查
        errors.AddRange(await limits.ErrorsAsync(package, ct));
        if (errors.Count > 0)
            return new Plan(null, source, new Dictionary<string, string>(), new Dictionary<string, string>(), Empty with { Errors = errors }, new Dictionary<string, long>());

        // 模組 key：預設用檔案的，衝突時不自動改名（改名會讓靠 key 的引用悄悄指到別的模組），由管理員用 moduleKeys 指定
        foreach (var code in body.ModuleKeys.Keys.Where(c => package.Modules.All(m => m.Code != c)))
            errors.Add($"moduleKeys: 積木包沒有模組 {code}");
        var finalKeys = new Dictionary<string, string>();
        var conflicts = new List<KeyConflict>();
        var taken = new HashSet<string>();
        foreach (var m in package.Modules)
        {
            var key = body.ModuleKeys.GetValueOrDefault(m.Code) ?? m.Key;
            finalKeys[m.Code] = key;
            if (!ModuleKey().IsMatch(key)) errors.Add($"moduleKeys.{m.Code}: 模組代碼 {key} 格式錯誤");
            else if (!taken.Add(key) || await modules.KeyExistsAsync(key, ct)) conflicts.Add(new KeyConflict(m.Code, key));
        }

        // 轉換代碼全站唯一；不自動改名（已轉出的單據靠它追溯）
        foreach (var c in package.Conversions)
            if (await conversions.GetByKeyAsync(c.Code, ct) is not null) errors.Add($"conversions.{c.Code}: 轉換代碼已被使用");

        // 事件與檢查的代碼同樣全站唯一（事實以事件鍵記帳，不自動改名）
        foreach (var e in package.Events)
            if (await events.GetByKeyAsync(e.Code, ct) is not null) errors.Add($"events.{e.Code}: 自動動作代碼已被使用");
        foreach (var c in package.Checks)
            if (await checks.GetByKeyAsync(c.Code, ct) is not null) errors.Add($"checks.{c.Code}: 檢查代碼已被使用");

        // 流程代碼同樣全站唯一，衝突不自動改名（J8）
        foreach (var f in package.ApprovalFlows)
            if (await approvalFlows.GetByKeyAsync(f.Code, ct) is not null) errors.Add(AppMessages.FlowCodeTaken(f.Code));
        errors.AddRange(ApprovalExcludeErrors(package, body.ExcludeFields.ToHashSet()));

        var hostConflicts = new List<string>();
        foreach (var m in package.Modules.Where(m => m.HostEntityKey is not null))
            if (await modules.HostEntityExistsAsync(m.HostEntityKey!, ct)) hostConflicts.Add(m.Code);

        var requires = RequiresOf(package);
        var requirement = await dependencies.CheckRequirementsAsync(requires, ct);
        var masters = await MastersAsync(package, knownMasters, ct);
        var unbound = await UnboundAsync(package, knownMasters, validation.Errors, ct);

        var existingGroups = await permissions.ListGroupsAsync(ct);
        var suggestions = package.Groups.Select(g =>
            existingGroups.FirstOrDefault(x => x.Key == g.Code) is { } hit
                ? new GroupSuggestion(g.Code, g.Name, "map", hit.Id)
                : new GroupSuggestion(g.Code, g.Name, "create", null)).ToList();

        // 群組對應的檢查（對應不存在、建立撞同名、mode 不對）；at 是 body 裡的位置：自己的 groupMap，或一起開啟的主檔 masters.<id>
        async Task<Dictionary<string, long>> CheckGroupsAsync(IReadOnlyList<AppGroup> groups, Dictionary<string, GroupMapEntry> map, string at)
        {
            var result = new Dictionary<string, long>();
            foreach (var (code, entry) in map)
            {
                var group = groups.FirstOrDefault(g => g.Code == code);
                if (group is null) { errors.Add($"{at}: 積木包沒有群組 {code}"); continue; }
                switch (entry?.Mode)
                {
                    case "map":
                        if (entry.GroupId is { } id && existingGroups.Any(g => g.Id == id)) result[code] = id;
                        else errors.Add($"{at}.{code}: 對應的群組不存在");
                        break;
                    case "create":
                        var lc = requestLocale.For(body.Locale);
                        if (await accounts.GroupNameExistsAsync(lc.Locale, group.Name.Resolve(lc).Trim(), null, ct))
                            // 開啟對話框可以改群組對應（#168），畫面與 API 同一條路；句子走訊息表（照請求語系），位置前綴不翻
                            errors.Add($"{at}.{code}: {messages.Get(requestLocale.Current, MessageText.AppGroupNameTaken, group.Name.Resolve(lc))}");
                        break;
                    case "skip":
                        break;
                    default:
                        errors.Add($"{at}.{code}: mode 必須是 map、create 或 skip");
                        break;
                }
            }
            return result;
        }
        var mapped = await CheckGroupsAsync(package.Groups, body.GroupMap, "groupMap");
        foreach (var g in package.Groups.Where(g => !body.GroupMap.ContainsKey(g.Code)))
            warnings.Add(messages.Get(requestLocale.Current, MessageText.AppGroupSkipped, g.Code));
        // 一起開啟的共用主檔：照 masters.<id> 做同一份檢查，預覽就擋，不等開啟遞迴到主檔才失敗（#168 審查必修 2）
        foreach (var m in masters.Previews.Where(p => p.Action == "open" && knownMasters.ContainsKey(p.Id)))
        {
            var master = knownMasters[m.Id];
            var map = body.Masters.GetValueOrDefault(m.Id) ?? [];
            await CheckGroupsAsync(master.Groups, map, $"masters.{m.Id}");
            foreach (var g in master.Groups.Where(g => !map.ContainsKey(g.Code)))
                warnings.Add(messages.Get(requestLocale.Current, MessageText.AppMasterGroupSkipped, master.Manifest.Name.Resolve(requestLocale.Current), g.Code));
        }
        // 簽核流程一律保留：被略過的群組由備援頂替，逐條列出（§14.4）；已對應＝groupMap 的 map 或 create，與開啟時的 groupIds 相同
        var mappedCodes = body.GroupMap.Where(kv => kv.Value?.Mode is "map" or "create").Select(kv => kv.Key).ToHashSet();
        // 頂替只放結構化清單，不再同時寫進 warnings（px1 T-08）；ModuleKey 用規劃好的最終鍵，共用主檔的模組用外部鍵
        var substitutions = package.ApprovalFlows.SelectMany(f => AppApprovalFlowCodec.Substitutions(f, mappedCodes, package.Groups,
            finalKeys.GetValueOrDefault(f.Module) ?? requirement.ExternalModuleKeys.GetValueOrDefault(f.Module) ?? f.Module)).ToList();
        errors.AddRange(RejectTransitionErrors(package, mappedCodes));
        // 通知收件人群組略過後的流程圖再驗一次結構（拿掉節點可能產生重複的線、留下沒有收件人的節點）：預覽就列出，不等開啟才失敗
        errors.AddRange(package.ApprovalFlows.SelectMany(f => AppPackageValidator.SkippedGroupErrors(f, mappedCodes)));
        // 同一個應用程式重開：型別不同、不會接回的孤兒欄位先在預覽警告（§7 刪除第 6 點）
        if (package.Contributions.Count > 0) warnings.AddRange((await orphans.MatchAsync(package, ct)).Warnings);
        warnings.AddRange(await TasksAutoEnableAsync(package, knownMasters, body.ExcludeFields.ToHashSet(), ct));

        return new Plan(null, source, finalKeys, requirement.ExternalModuleKeys,
            new OpenPreview(errors, conflicts, hostConflicts, [.. requirement.Missing, .. masters.Missing], suggestions, warnings,
                masters.Previews, unbound) { ApprovalSubstitutions = substitutions, AiExcludedFields = [.. AiExcludedFieldsOf(package, knownMasters, body.ExcludeFields.ToHashSet()),
                    .. MasterAiExcludedFieldsOf(masters.Previews, knownMasters)] },
            mapped, masters.Order);
    }

    /// <summary>
    /// 開啟時對共用主檔的權限有哪些不會套用（#570）。貢獻的欄位與要建立的群組都還不存在，用暫代的；接回的孤兒用既有的欄位。
    /// 這次才一起自動開啟的主檔沒有人有權限可比，不看。只給預覽用，開啟時寫好欄位後另外算一次。
    /// </summary>
    /// <returns>不套用的項目，與「群組原本看得到、開啟後改成隱藏」的說明（#598，照套、不擋）。</returns>
    public async Task<(List<GroupMap.MasterNotApplied> NotApplied, List<string> Hides)> MasterNotAppliedAsync(Plan plan, OpenAppBody body, CancellationToken ct)
    {
        var package = plan.Source!.Package;
        if (package.Contributions.Count == 0) return ([], []);
        var masters = new List<App>();
        foreach (var r in package.Manifest.Requires.Masters)
            if (await apps.GetByKeyAsync(r.Id, ct) is { Kind: AppKind.Master } master) masters.Add(master);
        var seeds = await symbols.SeedsAsync(masters, ct);
        var ids = new Dictionary<string, long>(seeds.Fields);
        var matched = (await orphans.MatchAsync(package, ct)).Inputs.ToDictionary(i => i.Prefix, StringComparer.Ordinal);
        foreach (var (prefix, input) in matched)
            foreach (var (code, id) in input.ReattachFields) ids[TemplateGraph.Qualify(prefix, code)] = id;
        var inputs = new List<GroupMap.MasterGrantInput>();
        foreach (var c in package.Contributions)
        {
            var prefix = $"{c.Master}/{c.Module}";
            if (!seeds.Modules.TryGetValue(prefix, out var host) || await modules.GetByIdAsync(host.Id, includeChildren: true, ct) is not { } module) continue;
            var preview = GroupMap.MasterGrantInput.Preview(module, prefix, c.Fields.Where(f => !matched[prefix].ReattachFields.ContainsKey(f.Code)), ids,
                reattached: c.Fields.Where(f => matched[prefix].ReattachFields.ContainsKey(f.Code)));
            inputs.Add(GroupMap.MasterGrantInput.Of(c, preview, fresh: true, c.Fields.Select(f => TemplateGraph.Qualify(prefix, f.Code)).ToHashSet(StringComparer.Ordinal),
                matched[prefix].ReattachFields.Values, name => ids.TryGetValue(name, out var id) ? id : null, _ => true));
        }
        var created = body.GroupMap.Where(kv => kv.Value.Mode == "create").Select((kv, i) => (kv.Key, Id: -(i + 1L))).ToDictionary(x => x.Key, x => x.Id);
        var groups = GroupMap.MasterGrantGroup.Of(package.Groups,
            code => plan.MappedGroups.TryGetValue(code, out var id) || created.TryGetValue(code, out id) ? id : null, await permissions.ListGroupsAsync(ct));
        var shares = await groupMaps.PlanMastersAsync(new App { Key = package.Manifest.Id, Status = AppStatus.Open }, groups, inputs,
            masters.Where(m => m.Status == AppStatus.Closed).Select(m => m.Id).ToHashSet(), ct);
        return (shares.Rows, shares.Hides.Select(h => MessageRef.Of(MessageText.AppFieldWillBeHidden, h.Group, h.Module, h.Field).Resolve(messages, requestLocale.Current)).ToList());
    }

    /// <summary>套件標 excludeFromAi: true、開啟時會寫入旗標的欄位（模組欄位與貢獻欄位，扣掉開啟時排除的；名稱多語設計 §8.1、Q5）。</summary>
    internal static IReadOnlyList<AiExcludedField> AiExcludedFieldsOf(
        AppPackageData package, IReadOnlyDictionary<string, AppPackageData> masters, IReadOnlySet<string> excluded)
    {
        var result = new List<AiExcludedField>();
        foreach (var m in package.Modules)
            foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => f.ExcludeFromAi == true))
            {
                var name = TemplateGraph.Qualify(m.Code, f.Code);
                if (!excluded.Contains(name)) result.Add(new AiExcludedField(name, m.Name, f.Label));
            }
        foreach (var c in package.Contributions)
        {
            var module = masters.GetValueOrDefault(c.Master)?.Modules.FirstOrDefault(x => x.Code == c.Module)?.Name
                ?? new I18nText([KeyValuePair.Create(I18nText.FallbackLocale, $"{c.Master}/{c.Module}")]);
            foreach (var f in c.Fields.Where(f => f.ExcludeFromAi == true))
                result.Add(new AiExcludedField(TemplateGraph.Qualify($"{c.Master}/{c.Module}", f.Code), module, f.Label));
        }
        return result;
    }

    /// <summary>
    /// 一起開啟（action = open）的共用主檔裡標 excludeFromAi: true 的欄位：主檔開啟時照樣寫入旗標，預覽也要列（i3c 審查 🟡3）。
    /// field 照擴充欄位的寫法「主檔/模組.欄位」；已開啟（bind）、重開（reopen）的主檔不會新建欄位，不列。
    /// </summary>
    internal static IEnumerable<AiExcludedField> MasterAiExcludedFieldsOf(
        IEnumerable<MasterPreview> previews, IReadOnlyDictionary<string, AppPackageData> masters) =>
        from p in previews
        where p.Action == "open" && masters.ContainsKey(p.Id)
        from m in masters[p.Id].Modules
        from f in m.Blocks.SelectMany(b => b.Fields)
        where f.ExcludeFromAi == true
        select new AiExcludedField(TemplateGraph.Qualify($"{p.Id}/{m.Code}", f.Code), m.Name, f.Label);

    private sealed record MasterPlan(List<string> Order, List<MissingDependency> Missing, List<MasterPreview> Previews);

    /// <summary>
    /// requires.masters 的主檔，連同主檔自己的 requires.masters，依相依順序（被依賴的在前）。已開啟的直接綁定、已關閉的重開；
    /// 還沒有的要在目錄或匯入套件裡找到主檔套件，否則 masterNotAvailable。
    /// </summary>
    private async Task<MasterPlan> MastersAsync(AppPackageData package, IReadOnlyDictionary<string, AppPackageData> known, CancellationToken ct)
    {
        var plan = new MasterPlan([], [], []);
        var visiting = new HashSet<string>();
        var existingGroups = await permissions.ListGroupsAsync(ct);
        async Task VisitAsync(string id)
        {
            if (plan.Order.Contains(id) || !visiting.Add(id)) return;
            var app = await apps.GetByKeyAsync(id, ct);
            List<string> requires;
            if (app is { Kind: AppKind.Master })
            {
                requires = app.Requires.Masters.Select(r => r.Id).ToList();
                plan.Previews.Add(new MasterPreview(id, app.NameI18n, app.Status == AppStatus.Open ? "bind" : "reopen", []));
            }
            else if (app is null && known.TryGetValue(id, out var master))
            {
                requires = master.Manifest.Requires.Masters.Select(r => r.Id).ToList();
                plan.Previews.Add(new MasterPreview(id, master.Manifest.Name, "open", master.Groups.Select(g =>
                    existingGroups.FirstOrDefault(x => x.Key == g.Code) is { } hit
                        ? new GroupSuggestion(g.Code, g.Name, "map", hit.Id)
                        : new GroupSuggestion(g.Code, g.Name, "create", null)).ToList()));
            }
            else
            {
                plan.Missing.Add(new MissingDependency("master", id, null, null, AppMessages.MasterNotAvailable));
                return;
            }
            foreach (var dep in requires) await VisitAsync(dep);
            plan.Order.Add(id);
        }
        foreach (var r in package.Manifest.Requires.Masters) await VisitAsync(r.Id);
        // 預覽依開啟順序列（被依賴的在前）
        plan.Previews.Sort((a, b) => plan.Order.IndexOf(a.Id).CompareTo(plan.Order.IndexOf(b.Id)));
        return plan;
    }

    /// <summary>
    /// 套件引用的主檔符號對不上：用主檔的定義（已開啟的用資料庫裡現在的樣子，客戶刪過或改過型別的基本欄位會在這裡現形；
    /// 沒開啟的用目錄與匯入的那份）再驗一次，比不看主檔時多出來的錯誤就是 unbound（§4.6），列出對不上的符號。
    /// </summary>
    private async Task<List<string>> UnboundAsync(
        AppPackageData package, IReadOnlyDictionary<string, AppPackageData> known, IReadOnlyList<string> baseline, CancellationToken ct)
    {
        var live = new Dictionary<string, AppPackageData>(known);
        foreach (var r in package.Manifest.Requires.Masters)
            if (await apps.GetByKeyAsync(r.Id, ct) is { Kind: AppKind.Master } app)
                live[r.Id] = await symbols.DefinitionAsync(app, known.GetValueOrDefault(r.Id), ct);
        return AppPackageValidator.Validate(package, live).Errors.Except(baseline).ToList();
    }

    /// <summary>
    /// 任務規則所在的模組關閉任務時，開啟會自動打開（<see cref="AppFlowInstaller.InstallTaskRulesAsync"/>），預覽先列出（任務設計 §4.4）。
    /// 本套件的模組看套件；主檔模組已開啟的看資料庫現在的開關，還沒開啟的看主檔套件。因 excludeFields 略過的規則不列。每個模組只列第一條規則。
    /// </summary>
    private async Task<List<string>> TasksAutoEnableAsync(AppPackageData package, IReadOnlyDictionary<string, AppPackageData> known, IReadOnlySet<string> exclude, CancellationToken ct)
    {
        var result = new List<string>();
        var seen = new HashSet<string>();
        // 與開啟時同一份轉換：引用被排除欄位的規則會被略過，不啟用模組。這裡只關心「解析得到與否」，Id 用佔位值
        var lookups = new AppReportCodec.Lookups(_ => "-", name => exclude.Contains(name) ? null : 1L, _ => 1L, AppReportCodec.TypesOf(package.Modules));
        foreach (var r in package.TaskRules.Where(r => r is not null))
        {
            if (AppTaskRuleCodec.ToInput(r, lookups).Input is null) continue;
            var target = r.Module ?? "";
            (bool Enabled, I18nText Name)? state = null;
            if (AppPackageValidator.MasterScope.Parse(target) is { } symbol)
            {
                if (await apps.GetByKeyAsync(symbol.App, ct) is { Kind: AppKind.Master } master)
                {
                    if (master.Modules.FirstOrDefault(m => m.Code == symbol.Module) is { } member
                        && await modules.GetByIdAsync(member.ModuleId, includeChildren: false, ct) is { } module)
                        state = (module.TasksEnabled, module.NameI18n);
                }
                else if (known.GetValueOrDefault(symbol.App)?.Modules.FirstOrDefault(m => m.Code == symbol.Module) is { } declared)
                    state = (declared.TasksEnabled != false, declared.Name);
            }
            else if (package.Modules.FirstOrDefault(m => m.Code == target) is { } local)
                state = (local.TasksEnabled != false, local.Name);
            if (state is { Enabled: false } off && seen.Add(target))
                result.Add(MessageRef.Of(MessageText.AppTaskRuleWillAutoEnable, r.Code, off.Name).Resolve(messages, requestLocale.Current));
        }
        return result;
    }

    /// <summary>簽核上限的系統層生效值（模組 null）；預覽、開啟、匯入共用。</summary>
    internal static async Task<Domain.Approvals.ApprovalLimitSet> SystemApprovalLimitsAsync(IPolicyReader policies, CancellationToken ct) => new(
        await policies.IntAsync(PolicyCatalog.ApprovalMaxStages, null, ct), await policies.IntAsync(PolicyCatalog.ApprovalMaxApprovers, null, ct),
        await policies.IntAsync(PolicyCatalog.ApprovalMaxDueHours, null, ct), await policies.IntAsync(PolicyCatalog.ApprovalMaxManagerLevel, null, ct),
        await policies.IntAsync(PolicyCatalog.ApprovalMaxBranches, null, ct));

    /// <summary>
    /// 被簽核流程引用的欄位（條件、使用者欄位、可編輯欄位）與掛流程的模組的狀態欄位不能排除（§14.4 第一點）：
    /// 排除會讓流程裝不起來，而流程一律保留、不略過。開啟精靈沒有欄位勾選畫面，這條只在 API 生效。
    /// </summary>
    private IEnumerable<string> ApprovalExcludeErrors(AppPackageData package, IReadOnlySet<string> exclude)
    {
        if (exclude.Count == 0 || package.ApprovalFlows.Count == 0) yield break;
        var fields = TemplateService.TemplateGraph.AllFields(AppPackageAdapter.ToTemplate(package));
        var seen = new HashSet<string>();
        foreach (var f in package.ApprovalFlows)
        {
            var status = package.Workflows.FirstOrDefault(w => w.Module == f.Module) is { } w ? TemplateService.TemplateGraph.Qualify(w.Module, w.StatusField) : null;
            foreach (var name in AppApprovalFlowCodec.ReferencedFields(f).Append(status).OfType<string>().Where(exclude.Contains))
                if (seen.Add(name))
                    yield return AppMessages.FlowFieldExcluded(fields.TryGetValue(name, out var field) ? field.Label.Resolve(requestLocale.Current) : name,
                        f.Name.Resolve(requestLocale.Current));
        }
    }

    /// <summary>
    /// 退回用的轉移（需簽核入口的 from → rejectTo）在開啟時因群組都沒對應而整條略過，第二趟存狀態機會被入口約束擋下（審查 S1）；
    /// 預覽用與安裝相同的規則（<see cref="AppFlowInstaller.TransitionSkipped"/>）先報出，預覽講的就是開啟會遇到的。
    /// </summary>
    private IEnumerable<string> RejectTransitionErrors(AppPackageData package, IReadOnlySet<string> mappedCodes)
    {
        var fields = TemplateService.TemplateGraph.AllFields(AppPackageAdapter.ToTemplate(package));
        var seen = new HashSet<string>();
        foreach (var f in package.ApprovalFlows.Where(f => f.RejectTo is not null))
        {
            if (package.Workflows.FirstOrDefault(w => w.Module == f.Module) is not { } w) continue;
            string Label(string option) =>
                fields.GetValueOrDefault(TemplateService.TemplateGraph.Qualify(w.Module, w.StatusField))?.Options.FirstOrDefault(o => o.Code == option)
                    ?.Label.Resolve(requestLocale.Current) ?? option;
            var entries = w.Transitions.Where(t => t.To == f.To && t.From != f.RejectTo && t.Approval is { Required: true }
                && !AppFlowInstaller.TransitionSkipped(t, mappedCodes.Contains));
            foreach (var e in entries)
                if (w.Transitions.FirstOrDefault(t => t.From == e.From && t.To == f.RejectTo && t.Approval is null) is { } back
                    && AppFlowInstaller.TransitionSkipped(back, mappedCodes.Contains))
                    foreach (var g in back.Groups.Distinct())
                    {
                        var message = AppMessages.RejectTransitionSkipped(g, Label(back.From), Label(back.To), f.Name.Resolve(requestLocale.Current));
                        if (seen.Add(message)) yield return message;
                    }
        }
    }

    public static AppRequires RequiresOf(AppPackageData package) => new()
    {
        Apps = package.Manifest.Requires.Apps.Select(a => new AppRequirement { Id = a.Id, Modules = [.. a.Modules] }).ToList(),
        Entities = [.. package.Manifest.Requires.Entities],
        Masters = package.Manifest.Requires.Masters.Select(a => new AppRequirement { Id = a.Id, Modules = [.. a.Modules] }).ToList()
    };

    private static Plan Fail(ServiceResult failure) =>
        new(failure, null, new Dictionary<string, string>(), new Dictionary<string, string>(), Empty, new Dictionary<string, long>());
}
