using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 由目前的成員模組重新產生套件（開啟後內容屬於客戶；開啟時的原文另存在 <c>Dynamic_AppBaseline</c> 當升級基準，匯出不用它）。
/// 表達不了的引用不匯出並記在 warnings（和範本匯出一致）；匯出的檔案一定要能被 v3 讀取器完整讀回。
/// </summary>
public sealed partial class AppExporter(
    TemplateExporter templates, IModuleRepository modules, IAppRepository apps, IPermissionRepository permissions,
    IConversionRepository conversions, IReportRepository reports, IPrintTemplateRepository printTemplates,
    IEventRepository events, ICheckRepository checks, ILedgerRepository ledgers, ISharedMasterRepository shared,
    AppPackageSource packages, ITaskRuleRepository taskRules, IApprovalFlowRepository approvalFlows, DynamicModules.Application.Common.RequestLocale requestLocale,
    DynamicModules.Application.Common.Localization.IMessageCatalog messages, IPeriodLockRepository periodLocks, ITraceTotalRepository traceTotals,
    MasterCheckOwnership masterChecks)
{
    [GeneratedRegex("[^a-zA-Z0-9_]")]
    private static partial Regex NotCode();

    /// <summary>依請求語系的訊息：下載對話框顯示的警告和檔案裡的是同一句（#199）。</summary>
    /// <summary>這個應用程式宣告的期間鎖定組（格式 25）：成員只帶本套件的模組，群組換成套件群組代號；鎖定日與歷程是客戶資料，不帶。</summary>
    private async Task<List<AppPeriodLock>> ExportPeriodLocksAsync(
        App app, IReadOnlyDictionary<long, string> codeOfModule, AppReportCodec.Names names, Func<long, string> groupCode, CancellationToken ct)
    {
        var snapshot = await periodLocks.LoadAsync(ct);
        var result = new List<AppPeriodLock>();
        foreach (var g in snapshot.Groups.Where(g => g.AppId == app.Id).OrderBy(g => g.Code, StringComparer.Ordinal))
        {
            var members = new List<AppPeriodLockMember>();
            foreach (var m in snapshot.Members.Where(m => m.GroupId == g.Id).OrderBy(m => m.Id))
            {
                if (!codeOfModule.TryGetValue(m.ModuleId, out var module) || names.Field(m.DateFieldId) is not { } date) continue;
                var statusFieldId = (await modules.GetByIdAsync(m.ModuleId, includeChildren: true, ct))?.Workflow?.StatusFieldId;
                var states = statusFieldId is { } sf ? m.OpenStateOptionIds.Select(o => names.Option(sf, o)).OfType<string>().ToList() : [];
                members.Add(new AppPeriodLockMember(module, date[(module.Length + 1)..], states.Count > 0 ? states : null));
            }
            var grants = snapshot.Grants.Where(x => x.GroupId == g.Id).ToList();
            result.Add(new AppPeriodLock(g.Code, g.NameI18n, members,
                grants.Where(x => x.CanLock).Select(x => groupCode(x.UserGroupId)).ToList(),
                grants.Where(x => x.CanUnlock).Select(x => groupCode(x.UserGroupId)).ToList(), g.AllowOpenRecords));
        }
        return result;
    }

    /// <summary>
    /// 同積木包的履約來源（格式 32，s3c K-04）：本應用程式、整合代碼為空的來源列照原樣輸出；狀態全列時省略 states。
    /// 引用的模組或欄位不在本積木包時省略該列。
    /// </summary>
    private async Task<List<AppTraceTotal>> ExportPackageTraceTotalsAsync(
        App app, IReadOnlyDictionary<long, string> codeOfModule, AppReportCodec.Names names, CancellationToken ct)
    {
        var result = new List<AppTraceTotal>();
        foreach (var s in (await traceTotals.ListSourcesOfAsync(app.Id, Integrations.IntegrationReconciler.PackageSourceCode, ct)).OrderBy(s => s.Id))
        {
            if (!codeOfModule.TryGetValue(s.SourceModuleId, out var module) || names.Field(s.TargetFieldId) is not { } target
                || names.Field(s.TraceFieldId) is not { } trace || names.Field(s.SumFieldId) is not { } sum) continue;
            List<string>? states = null;
            if (s.StatesMode == TraceTotalSource.Explicit
                && (await modules.GetByIdAsync(s.StateModuleId, includeChildren: false, ct))?.Workflow?.StatusFieldId is { } sf)
                states = s.States.Select(o => names.Option(sf, o)).OfType<string>().ToList();
            result.Add(new AppTraceTotal(target, module, trace, sum, states is { Count: > 0 } ? states : null));
        }
        return result;
    }

    private string Text(string key, params object[] args) => messages.Get(requestLocale.Current, key, args);

    /// <summary>編解碼器回的略過原因：依請求語系解析、去掉重複後接成一串。</summary>
    private string Reasons(IEnumerable<MessageRef> errors) => string.Join(Text(MessageText.UpgradeDetailSeparator),
        errors.Select(e => e.Resolve(messages, requestLocale.Current)).Distinct());

    /// <summary>Errors 不為空時整份不能匯出（呼叫端回 409），Package 只供內部合併路徑使用。</summary>
    public sealed record Exported(AppPackageData Package, List<string> Warnings, List<string>? Errors = null)
    {
        public List<string> Errors { get; init; } = Errors ?? [];
        /// <summary>
        /// 可修改群組是空清單的狀態（gr1 P2-02）：這樣的套件無法再開啟（套件不收空清單，也不能退回「全部人」），下載匯出要整份拒絕（400）並列出這些狀態。
        /// 以來源模組的狀態機為準：共用主檔省略流程、流程因選項對不上被略過時照樣列入。Package 照實帶空清單，只供內部比對與合併路徑使用。
        /// </summary>
        public List<MessageRef> EmptyEditGroups { get; init; } = [];
        /// <summary>下載用套件補了繁中的名稱（<see cref="FillNames"/> 才有）。</summary>
        public IReadOnlyList<AppExportNameFill.Group> NameFills { get; init; } = [];
        /// <summary>升級比對用：宣告讀不出來、但可以用新版重建的整合代號 → 說明；Package 裡沒有它們。</summary>
        public IReadOnlyDictionary<string, string> Rebuildable { get; init; } = new Dictionary<string, string>();
        /// <summary>匯出用的群組代號 → 群組 id；比對模式把現況的權限換回客戶群組（套件更新設計 §6.2.1）。</summary>
        public IReadOnlyDictionary<string, long> GroupIds { get; init; } = new Dictionary<string, long>();
    }

    /// <summary>
    /// 使用者套件看得到的一個主檔模組（共用主檔 §9）：主檔名下的基本欄位加上本應用程式名下的貢獻（對照列含 /），
    /// 用主檔符號 &lt;主檔 id&gt;/&lt;模組代號&gt; 匯出一次。Names 給使用者模組的帶值、守衛、轉換、報表解析主檔符號；
    /// Module 是匯出結果（只用來挑出本應用程式的貢獻欄位）。
    /// </summary>
    private sealed record MasterView(
        App Master, string MemberCode, Module Source, string Symbol, TemplateModule Module, AppReportCodec.Names Names,
        Dictionary<long, string> OwnFields, Dictionary<long, string> OwnBlocks, Dictionary<TemplateField, long> FieldIds,
        ExportCodes Codes, bool Warnings, Dictionary<long, List<string>> FieldWarnings);

    /// <param name="compare">
    /// 比對模式（套件更新設計 §6.1，T4）：升級預覽的現況 C。一般應用程式也帶停用欄位（停用是「啟用狀態」這個屬性，不是刪除）。
    /// </param>
    public async Task<Exported> ExportAsync(App app, CancellationToken ct, bool compare = false)
    {
        var isMaster = app.Kind == AppKind.Master;
        var all = await modules.ListAsync(ct);
        var members = new List<Module>();
        foreach (var member in app.Modules.OrderBy(m => m.Code, StringComparer.Ordinal))
            if (await modules.GetByIdAsync(member.ModuleId, includeChildren: true, ct) is { } m) members.Add(m);
        var codeOfModule = app.Modules.ToDictionary(m => m.ModuleId, m => m.Code);
        var keyToCode = members.ToDictionary(m => m.Key, m => codeOfModule[m.Id]);

        // 別的應用程式（含共用主檔）的模組：key → (模組代號, 應用程式 id, 是不是主檔)
        var allApps = await apps.ListAsync(ct);
        var moduleKeyById = all.ToDictionary(m => m.Id, m => m.Key);
        var external = new Dictionary<string, (string Code, string App, AppKind Kind)>();
        foreach (var other in allApps.Where(a => a.Id != app.Id))
            foreach (var m in other.Modules.Where(m => moduleKeyById.ContainsKey(m.ModuleId)))
                external[moduleKeyById[m.ModuleId]] = (m.Code, other.Key, other.Kind);
        // 主檔歸 requires.masters、不進 requires.apps（共用主檔 §9，第二輪必修 1）
        var usedApps = new Dictionary<string, HashSet<string>>();
        var usedMasters = new Dictionary<string, HashSet<string>>();
        static void Use(Dictionary<string, HashSet<string>> used, string id, string code)
        {
            if (!used.TryGetValue(id, out var set)) used[id] = set = [];
            set.Add(code);
        }
        (string Code, string? App)? Target(string key, bool record)
        {
            if (keyToCode.TryGetValue(key, out var code)) return (code, null);
            if (!external.TryGetValue(key, out var ext)) return null;
            if (ext.Kind == AppKind.Template) return null; // 範本不能被依賴：參照略過、不進 requires
            if (record) Use(ext.Kind == AppKind.Master ? usedMasters : usedApps, ext.App, ext.Code);
            return (ext.Code, ext.App);
        }
        (string Code, string? App)? RefTarget(string key) => Target(key, record: true);

        var bindings = await apps.GetBindingsAsync(app.Id, ct);
        var warnings = new List<string>();
        var views = isMaster ? [] : await MasterViewsAsync(app, allApps, bindings, key => Target(key, record: false), compare, ct);
        var masterNames = views.Count == 0 ? null : views.Select(v => v.Names).Aggregate(AppReportCodec.Names.Or);

        // 整合建立的欄位、事件、檢查不進一般 section（它們屬於 integrations 宣告）；其餘欄位、區塊、選項保留開啟時的代號
        var allIntegrationRows = await apps.ListIntegrationsAsync(ct);
        var integrationRows = allIntegrationRows.Where(r => r.AppId == app.Id).ToList();
        // 自己的整合讀不出來（#578）：分不出哪些欄位、事件是整合的，整份不能匯出，也不能拿來做升級比對
        // 匯出沒有交易：轉換只讀這一次，歸屬、一般轉換與整合比例都取自同一份快照，途中被刪掉重建也不會混用
        var allConversions = await conversions.ListAsync(ct);
        // 登記的 id 指到別的模組的欄位、別的轉換也算讀不出來：照著它排除會漏掉整合的、反而拿掉客戶的
        var misplaced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in integrationRows)
            if (IntegrationRegistry.Items(r) is { } listed && (await IntegrationIdentity.FieldsMisplacedAsync(app, listed, modules, ct)
                || allConversions.Any(c => IntegrationIdentity.ConversionMisplaced(listed, c, allConversions)))) misplaced.Add(r.Code);
        var damaged = integrationRows.Where(r => misplaced.Contains(r.Code) || IntegrationRegistry.Damage(app, r) is not null).ToList();
        // 升級比對：只有宣告壞掉的可以用新版重建，另外列，由預覽看新版有沒有它（#578）
        var rebuildable = compare ? damaged.Where(r => !misplaced.Contains(r.Code) && IntegrationRegistry.Rebuildable(app, r)).ToList() : [];
        var unreadable = damaged.Except(rebuildable).Select(r => IntegrationRegistry.Unreadable(app, r).Resolve(messages, requestLocale.Current)).ToList();
        var integrationItems = integrationRows.Select(r => IntegrationRegistry.Items(r)).OfType<IntegrationItems>().ToList();
        var excludedFields = integrationItems.SelectMany(i => i.Fields.Select(f => f.FieldId)).ToHashSet();
        // 夥伴觸發事件（s2e §4.10、T-43）掛在夥伴的模組上：任何積木包的整合登記的事件都不屬於這份套件的 events
        // 別的積木包有一筆損壞的登記時不讓這份匯出（與升級比對）失敗（#557）：改用它宣告的事件代號排除，免得它的事件被當成這份套件的
        IEnumerable<string> EventsOf(AppIntegration r) =>
            allApps.FirstOrDefault(a => a.Id == r.AppId) is not { } other ? IntegrationRegistry.Items(r)?.Events ?? []
            : IntegrationRegistry.Read(other, r) is var read && read.Items is { } trusted ? trusted.Events
            : (IntegrationRegistry.Items(r)?.Events ?? []).Union(read.Decl?.Events.Select(e => e.Code) ?? []);
        var excludedEvents = allIntegrationRows.SelectMany(EventsOf).ToHashSet();
        var excludedChecks = integrationItems.SelectMany(i => i.Checks).ToHashSet();
        // 轉換依 id 認擁有權（#198，同 #194／#196）：客戶刪掉整合轉換後同代號自建的不屬於整合
        var integrationConversions = allConversions
            .Where(c => integrationItems.Any(i => i.Conversions.Contains(c.Key) && !IntegrationReconciler.NotOwned(i, c.Key, c)))
            .ToDictionary(c => c.Key);
        // 主檔匯出依歸屬：貢獻欄位與它們的區塊屬於貢獻者，孤兒沒有任何一份套件擁有，都不匯出（孤兒列在警告）
        var foreignBlocks = new HashSet<long>();
        if (isMaster)
        {
            var orphans = await shared.ListOrphansAsync(null, ct);
            foreach (var m in members)
            {
                excludedFields.UnionWith((await shared.ListContributedFieldsAsync(m.Id, ct)).Select(f => f.FieldId));
                foreignBlocks.UnionWith((await shared.ListBlockOwnersAsync(m.Id, ct)).Select(b => b.BlockId));
                foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => orphans.Any(o => o.FieldId == f.Id)))
                {
                    excludedFields.Add(f.Id);
                    warnings.Add(Text(MessageText.ExportOrphanField, m.NameI18n.Resolve(requestLocale.Current), f.LabelI18n.Resolve(requestLocale.Current)));
                }
            }
        }
        var codes = ExportCodeBook(members, codeOfModule, bindings, excludedFields);
        var exported = await templates.ExportMembersAsync(members, m => codeOfModule[m.Id], RefTarget, ct, codes,
            includeInactive: isMaster || compare, external: masterNames,
            templateOf: key => external.TryGetValue(key, out var e) && e.Kind == AppKind.Template ? e.App : null);
        warnings.AddRange(exported.Warnings);
        var names = masterNames is null ? exported.Names : AppReportCodec.Names.Or(exported.Names, masterNames);
        // 貢獻欄位的設定也可能引用本應用程式自己的模組（s3c4：品項的收入科目守衛、啟用過濾引用會計科目的欄位），
        // 主檔逐一匯出時還沒有本應用程式的符號而被略過；有略過的主檔模組帶全部符號再匯出一次，否則守衛在匯出檔與升級比對的現況裡消失
        for (var i = 0; i < views.Count; i++)
            if (views[i].Warnings)
            {
                var v = views[i];
                var again = await templates.ExportMembersAsync([v.Source], _ => v.Symbol, key => Target(key, record: false), ct, v.Codes,
                    includeInactive: true, external: names);
                views[i] = v with
                {
                    Module = again.Modules.Single(), Names = again.Names, FieldIds = again.FieldIds,
                    Warnings = again.Warnings.Count > 0, FieldWarnings = again.FieldWarnings
                };
            }

        // 群組：Key 當代號（自動產生的 g-xxxx 含連字號，換成合法代號）；用到才輸出。模組權限、貢獻權限、欄位例外共用這一個（第二輪必修 2）
        var groupList = (await permissions.ListGroupsAsync(ct)).OrderBy(g => g.Id).ToList();
        var codeOfGroup = new Dictionary<long, string>();
        var usedCodes = new HashSet<string>();
        string GroupCode(long id)
        {
            if (codeOfGroup.TryGetValue(id, out var existing)) return existing;
            var key = groupList.First(g => g.Id == id).Key;
            var code = NotCode().Replace(key, "_");
            if (code.Length == 0 || !char.IsAsciiLetterLower(code[0])) code = "g" + code;
            code = code.Length > 40 ? code[..40] : code;
            for (var i = 2; !usedCodes.Add(code); i++) code = (code.Length > 36 ? code[..36] : code) + "_" + i;
            return codeOfGroup[id] = code;
        }
        var groupIdOfKey = groupList.ToDictionary(g => g.Key, g => g.Id);

        // 模組權限裡的群組 Key 換成代號；主檔模組的權限只帶主檔自己授予的（steward），不是重算後的有效值
        var declared = isMaster ? (await packages.FindAsync(app.Key, ct))?.Package : null;
        var masterGroups = new Dictionary<long, HashSet<long>>();
        var moduleList = new List<TemplateModule>();
        foreach (var (m, module) in exported.Modules.Select(x => (members.First(mm => codeOfModule[mm.Id] == x.Code), x)))
        {
            if (!isMaster)
            {
                moduleList.Add(module with
                {
                    Permissions = module.Permissions.Where(p => groupIdOfKey.ContainsKey(p.Group))
                        .Select(p => p with { Group = GroupCode(groupIdOfKey[p.Group]) }).ToList()
                });
                continue;
            }
            var own = (await shared.ListGrantsAsync(m.Id, ct)).Where(g => g.SourceKind == GrantSource.Master && g.AppId == app.Id).ToList();
            masterGroups[m.Id] = own.Select(g => g.GroupId).ToHashSet();
            var blockCodes = m.Blocks.Where(b => foreignBlocks.Contains(b.Id)).Select(b => codes.Block(b.Id)).ToHashSet();
            moduleList.Add(module with
            {
                Blocks = module.Blocks.Where(b => !blockCodes.Contains(b.Code)).ToList(),
                Permissions = GrantPermissions(own, GroupCode, MessageText.ExportModuleScopeNarrowed, module.Code, warnings),
                Extensible = declared?.Modules.FirstOrDefault(x => x.Code == module.Code)?.Extensible ?? true
            });
        }

        var fieldAccess = new List<AppFieldAccess>();
        var optionScopes = new List<AppOptionScope>();
        foreach (var m in members)
        {
            var rows = await permissions.LoadModuleRowsAsync(m, ct);
            foreach (var p in rows.FieldPermissions)
                if (exported.Names.Field(p.FieldId) is { } field && groupList.Any(g => g.Id == p.GroupId)
                    && (!isMaster || masterGroups[m.Id].Contains(p.GroupId)))
                    fieldAccess.Add(new AppFieldAccess(field, GroupCode(p.GroupId), p.Access));
            foreach (var scope in rows.OptionScopes.GroupBy(o => o.OptionId))
            {
                var module = codeOfModule[m.Id];
                // 選項所屬欄位必須實際匯出（沒停用、沒被省略），否則 optionScopes 會指到檔案裡不存在的選項，重新匯入時被拒
                var owner = m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Options.Any(o => o.Id == scope.Key && o.Active));
                var option = owner?.Options.First(o => o.Id == scope.Key);
                if (owner is null || option is null || exported.Names.Option(owner.Id, option.Id) is null || exported.Names.Field(owner.Id) is null) continue;
                var existing = scope.Select(s => s.GroupId).Distinct().Where(id => groupList.Any(g => g.Id == id)).ToList();
                // 主檔匯出只帶 steward 群組；只限定給別的群組的選項改成只限 steward，
                // 整筆不帶會讓另一個庫變成所有人可見（只收緊、不放寬）
                if (isMaster && existing.Count > 0)
                {
                    var own = existing.Where(masterGroups[m.Id].Contains).ToList();
                    existing = own.Count > 0 ? own : masterGroups[m.Id].ToList();
                }
                var scopeGroups = existing.Select(GroupCode).ToList();
                // 範圍指向的群組都已不存在（殘留資料）：匯出空範圍會被匯入驗證退回，所以不匯出並告知
                if (scopeGroups.Count == 0)
                {
                    warnings.Add(Text(MessageText.ExportOptionScopeSkipped, module, codes.Option(option.Id)));
                    continue;
                }
                optionScopes.Add(new AppOptionScope($"{module}.{codes.Option(option.Id)}", scopeGroups));
            }
        }

        // 貢獻參照欄位指向的主檔也收進 requires.masters；只收真的是主檔的（審查 P2-1）
        var masterKeys = allApps.Where(a => a.Kind == AppKind.Master).Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
        var contributions = new List<AppContribution>();
        foreach (var view in views)
            if (await ContributionOfAsync(app, view, GroupCode, warnings, ct) is { } contribution)
            {
                contributions.Add(contribution);
                foreach (var f in contribution.Fields.Where(f => f.Type == FieldType.Reference))
                    if (TemplateGraph.ConfigObject(f.Config, "refTarget") is { } t && TemplateGraph.ConfigString(t, "app") is { } refApp
                        && masterKeys.Contains(refApp) && TemplateGraph.ConfigString(t, "key") is { } refKey)
                        Use(usedMasters, refApp, refKey);
            }

        var masterTargets = views.ToDictionary(v => v.Source.Id, v => v.Symbol);
        var emptyEditGroups = new List<MessageRef>();
        var workflows = ExportWorkflows(members, codeOfModule, names, GroupCode, warnings, emptyEditGroups);
        var conversionList = ExportConversions(app, allConversions.Where(c => !integrationConversions.ContainsKey(c.Key)), members, codeOfModule, masterTargets, names, warnings);
        var reportList = await ExportReportsAsync(app, names, GroupCode, warnings, ct);
        var printList = await ExportPrintTemplatesAsync(members, codeOfModule, keyToCode, names, warnings, ct);
        var ledgerList = await ExportLedgersAsync(members, codeOfModule, names, warnings, ct);
        var eventList = await ExportEventsAsync(members, keyToCode, names, id => groupList.Any(g => g.Id == id) ? GroupCode(id) : null, warnings, excludedEvents, ct);
        // 使用者應用程式掛在主檔上的檢查跟著擁有者走，不屬於主檔
        if (isMaster) excludedChecks.UnionWith(await masterChecks.ForeignKeysAsync(app.Id, members.Select(m => m.Id), ct));
        var ownedOnMasters = isMaster ? [] : (await masterChecks.OwnedAsync(app.Id, masterTargets.Keys, ct)).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var checkList = await ExportChecksAsync(members, codeOfModule, masterTargets, ownedOnMasters, names, warnings, excludedChecks, ct);
        var taskRuleList = await ExportTaskRulesAsync(app, isMaster, members, codeOfModule, masterTargets, names, warnings, ct);
        // 主檔不帶狀態機，流程也不匯出（主檔模組本來就沒有套件帶來的狀態機，沿用下面的警告）
        var (approvalList, approvalErrors) = isMaster ? (new List<AppApprovalFlow>(), new List<string>()) : await ExportApprovalFlowsAsync(members, codeOfModule, names,
            workflows.Select(w => w.Module).ToHashSet(), id => groupList.Any(g => g.Id == id) ? GroupCode(id) : null, warnings, compare, ct);
        // 主檔套件格式 19 起可帶唯一類檢查（C-16）；其他種類的檢查和流程一樣帶不走
        var ownCodes = moduleList.Select(m => m.Code).ToHashSet(StringComparer.Ordinal);
        var carried = isMaster ? checkList.Where(c => AppPackageValidator.FitsMaster(c, ownCodes)).ToList() : checkList;
        if (isMaster && workflows.Count + conversionList.Count + printList.Count + ledgerList.Count + eventList.Count + (checkList.Count - carried.Count) > 0)
        {
            // 主檔套件不收流程（§4.1）：客戶在設計器加的就留在資料庫，不寫進檔案，否則匯出的檔案會被匯入驗證退回
            warnings.Add(Text(MessageText.ExportMasterFlowsOmitted));
            workflows = []; conversionList = []; printList = []; ledgerList = []; eventList = [];
        }
        // 和基準比對時全部留著，否則客戶加的檢查會看不到
        if (!compare) checkList = carried;

        var entities = exported.Modules.Where(m => m.HostEntityKey is not null).Select(m => m.HostEntityKey!)
            .Concat(exported.Modules.SelectMany(m => m.Blocks).SelectMany(b => b.Fields)
                .Where(f => f.Type == FieldType.Reference)
                .Select(f => TemplateGraph.ConfigObject(f.Config, "refTarget"))
                .Where(t => t is not null && TemplateGraph.ConfigString(t.Value, "kind") == ReferenceTarget.EntityKind)
                .Select(t => TemplateGraph.ConfigString(t!.Value, "key")!))
            .Distinct().Order(StringComparer.Ordinal).ToList();
        // requires.masters：開啟時的宣告加上匯出時實際引用到的主檔
        foreach (var r in app.Requires.Masters)
            foreach (var code in r.Modules.DefaultIfEmpty()) if (code is null) { if (!usedMasters.ContainsKey(r.Id)) usedMasters[r.Id] = []; } else Use(usedMasters, r.Id, code);
        static List<AppRequirementData> Requirements(Dictionary<string, HashSet<string>> used) =>
            used.OrderBy(a => a.Key, StringComparer.Ordinal)
                .Select(a => new AppRequirementData(a.Key, a.Value.Order(StringComparer.Ordinal).ToList())).ToList();
        var requires = new AppManifestRequires(Requirements(usedApps), entities, Requirements(usedMasters));

        // 期間鎖定組（格式 25）：只帶這個應用程式宣告的組與本套件模組的成員；鎖定日與歷程是客戶的資料，不匯出
        var lockList = isMaster ? [] : await ExportPeriodLocksAsync(app, codeOfModule, names, GroupCode, ct);
        var traceTotalList = isMaster ? [] : await ExportPackageTraceTotalsAsync(app, codeOfModule, names, ct);
        var groups = codeOfGroup.OrderBy(g => g.Key)
            .Select(g => new AppGroup(g.Value, groupList.First(x => x.Id == g.Key).NameI18n)).ToList();
        var package = new AppPackageData(
            AppPackageData.FormatName, AppPackageData.CurrentFormatVersion,
            new AppManifest(app.Key, app.PackageVersion, app.NameI18n, null, app.Icon, null, requires, app.Kind == AppKind.App ? null : AppManifest.KindNameOf(app.Kind)),
            groups, moduleList, fieldAccess, optionScopes, reportList, null, workflows, conversionList, eventList, printList,
            checkList, ledgerList, ExportIntegrations(app, integrationConversions), contributions, taskRuleList, approvalList)
        { SeedRecords = DeclaredSeeds(declared, moduleList), Feeds = DataFeedService.FeedDeclarations.Parse(app.FeedsJson) is { Count: > 0 } feeds ? feeds : null,
          PeriodLocks = lockList.Count > 0 ? lockList : null, TraceTotals = traceTotalList.Count > 0 ? traceTotalList : null,
          Structures = StructureService.StructureDeclarations.Parse(app.StructuresJson) is { Count: > 0 } structures ? structures : null,
          // 排程只帶出廠時間；啟用與執行身分是客戶的設定，本來就不在宣告裡（D-57）
          Plans = PlanService.PlanDeclarations.Parse(app.PlansJson) is { Count: > 0 } plans ? plans : null };
        if (!compare) package = WithoutIdleRemaining(package, warnings);
        if (!compare) package = package with { UpgradeTogether = await ExportUpgradeTogetherAsync(app, package, codeOfGroup, ct) };
        // groups 在上面各步驟用到才加進 codeOfGroup，最後才組出來
        return new Exported(package, warnings, [.. unreadable, .. exported.Errors, .. approvalErrors])
        {
            GroupIds = codeOfGroup.ToDictionary(g => g.Value, g => g.Key), EmptyEditGroups = emptyEditGroups,
            Rebuildable = rebuildable.ToDictionary(r => r.Code, r => IntegrationRegistry.Unreadable(app, r).Resolve(messages, requestLocale.Current))
        };
    }

    /// <summary>
    /// remainingOnly 靠以該欄位當追溯欄位的明細轉換判斷可轉量；轉換被刪掉，或因引用失效沒有匯出時，拿掉 remainingOnly 並警告，
    /// 否則匯入驗證會退回這份檔案。和匯入驗證用同一份判斷（<see cref="AppPackageValidator.TracedByConversion"/>）。
    /// </summary>
    private AppPackageData WithoutIdleRemaining(AppPackageData p, List<string> warnings)
    {
        var used = p.Conversions.Concat(p.Integrations.SelectMany(g => g.Conversions ?? [])).ToList();
        JsonElement Config(string module, string code, JsonElement config)
        {
            if (TemplateGraph.ConfigObject(config, "linePick") is not { } pick || !pick.TryGetProperty("remainingOnly", out _)
                || AppPackageValidator.TracedByConversion(used, module, code)) return config;
            warnings.Add(Text(MessageText.ExportRemainingOnlySkipped, module, code));
            var node = System.Text.Json.Nodes.JsonObject.Create(config)!;
            node["linePick"]!.AsObject().Remove("remainingOnly");
            return JsonSerializer.SerializeToElement(node);
        }
        return p with
        {
            Modules = p.Modules.Select(m => m with
            {
                Blocks = m.Blocks.Select(b => b with { Fields = b.Fields.Select(f => f with { Config = Config(m.Code, f.Code, f.Config) }).ToList() }).ToList()
            }).ToList(),
            Integrations = p.Integrations.Select(g => g with { Fields = g.Fields.Select(f => f with { Config = Config(f.Module, f.Code, f.Config) }).ToList() }).ToList()
        };
    }

    /// <summary>
    /// upgradeTogether（ac2r R-03）是作者的宣告、沒有存進資料庫：照目前版本的基準原文帶出，匯出檔裡已經沒有的項目拿掉，
    /// 剩不到兩項的整組拿掉（留著會讓匯出檔讀不回去）。帶群組的項目把基準的群組代號換成匯出檔的（同一個客戶群組）；
    /// 兩個代號對到同一個客戶群組時，同一項只留第一次。
    /// </summary>
    private async Task<List<AppUpgradeTogether>?> ExportUpgradeTogetherAsync(
        App app, AppPackageData exported, IReadOnlyDictionary<long, string> codeOfGroup, CancellationToken ct)
    {
        if (await apps.GetBaselineAsync(app.Id, ct) is not { } row || (await packages.ReadAsync(row.PackageJson, ct)).Package?.UpgradeTogether is not { Count: > 0 } declared)
            return null;
        var codes = (exported.Groups ?? []).Select(g => g.Code).ToList();
        long? GroupOf(string code) => codes.IndexOf(code) is var at and >= 0 ? at + 1 : null;
        var existing = Upgrade.UpgradeItems.Extract(exported, GroupOf, _ => true);
        var groupMap = JsonSerializer.Deserialize<Dictionary<string, long?>>(row.GroupMapJson) ?? [];
        string Rewritten(string id) => existing.ContainsKey(id) || id.LastIndexOf(':') is not (> 0 and var at)
            || groupMap.GetValueOrDefault(id[(at + 1)..]) is not { } group || !codeOfGroup.TryGetValue(group, out var code) ? id : $"{id[..at]}:{code}";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = declared.Where(g => g?.Items is not null).Select(g => new AppUpgradeTogether(g.Items.Where(id => id is not null).Select(Rewritten)
                .Where(id => Upgrade.UpgradeItems.ResolveDeclared(id, existing, GroupOf) is not null && seen.Add(id)).ToList()))
            .Where(g => g.Items.Count >= 2).ToList();
        return kept.Count > 0 ? kept : null;
    }

    /// <summary>
    /// 出廠記錄照開啟用的套件宣告原樣帶出（C-17），不拿現在的主檔資料當出廠宣告。已經匯出不了的模組、欄位、選項拿掉，匯出檔才讀得回去。
    /// </summary>
    private static List<AppSeedRecord>? DeclaredSeeds(AppPackageData? declared, List<TemplateModule> exported)
    {
        var result = new List<AppSeedRecord>();
        foreach (var seed in declared?.SeedRecords ?? [])
        {
            if (exported.FirstOrDefault(m => m.Code == seed.Module) is not { } module) continue;
            var fields = module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Code, StringComparer.Ordinal);
            var values = new System.Text.Json.Nodes.JsonObject();
            foreach (var (code, value) in seed.Values)
                if (fields.TryGetValue(code, out var field)
                    && (field.Type != FieldType.Enum || field.Options.Any(o => o.Code == value?.ToString())))
                    values[code] = value?.DeepClone();
            if (values.Count > 0) result.Add(new AppSeedRecord(seed.Module, values));
        }
        return result.Count == 0 ? null : result;
    }

    /// <summary>
    /// 簽核流程（簽核設計 §14.4）：每個成員模組的流程取目前版本，停用的也匯出，依（模組、目標狀態的選項順序、優先序）排序；
    /// 歷史版本、實例、任務、歷程、代理、版面不匯出；格式 9 起一律以流程圖輸出（流程圖設計 §13 第 5 點，fg6 拆掉 U24 的略過與 409）。表達不了的流程不略過、整份 409（略過會讓 direct 入口在重新匯入後少簽，計畫 U7）：
    /// 有流程或需簽核轉移、但狀態機沒匯出（引用了停用選項），也算錯誤。
    /// </summary>
    private async Task<(List<AppApprovalFlow> Flows, List<string> Errors)> ExportApprovalFlowsAsync(
        List<Module> members, Dictionary<long, string> codeOf, AppReportCodec.Names names, IReadOnlySet<string> exportedWorkflows,
        Func<long, string?> groupCode, List<string> warnings, bool compare, CancellationToken ct)
    {
        var flows = new List<AppApprovalFlow>();
        var errors = new List<string>();
        foreach (var m in members)
        {
            var current = await approvalFlows.ListCurrentByModuleAsync(m.Id, ct);
            if (current.Count == 0 && m.Workflow?.Transitions.Any(t => t.Approval is { Required: true }) != true) continue;
            var module = codeOf[m.Id];
            if (m.Workflow is not { } w || !exportedWorkflows.Contains(module))
            {
                errors.Add(AppMessages.ExportWorkflowMissing(m.NameI18n.Resolve(requestLocale.Current)));
                continue;
            }
            var order = m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == w.StatusFieldId)?.Options
                .OrderBy(o => o.Sequence).Select((o, i) => (o.Id, i)).ToDictionary(x => x.Id, x => x.i) ?? [];
            foreach (var s in current.OrderBy(s => order.GetValueOrDefault(s.Flow.ToOptionId, int.MaxValue)).ThenBy(s => s.Flow.Priority))
            {
                var (flow, flowErrors) = AppApprovalFlowCodec.ToPackage(s.Flow, s.Definition, module, w.StatusFieldId, names, groupCode, requestLocale.Current, compare);
                if (flow is null) errors.AddRange(flowErrors);
                else flows.Add(flow);
            }
        }
        return (flows, errors);
    }

    /// <summary>
    /// 應用程式直接用到的每個主檔模組，各匯出一次（基本欄位＋本應用程式的貢獻，停用的也算）。
    /// 貢獻欄位的設定可能引用另一個主檔的欄位（txh：往來對象上預設稅別的守衛引用稅別的「啟用」），逐一匯出時解析不到而被略過；
    /// 這種模組在拿到全部主檔的符號後再匯出一次，否則守衛、帶值會在匯出檔與升級比對的現況裡消失。
    /// </summary>
    private async Task<List<MasterView>> MasterViewsAsync(
        App app, IReadOnlyList<App> allApps, AppBindings own, Func<string, (string Code, string? App)?> target, bool compare, CancellationToken ct)
    {
        var views = new List<MasterView>();
        var retry = new List<(int Index, ExportCodes Codes)>();
        foreach (var use in (await shared.ListUsesAsync(ct)).Where(u => u.AppId == app.Id))
        {
            if (allApps.FirstOrDefault(a => a.Id == use.MasterAppId) is not { } master) continue;
            var baseBindings = await apps.GetBindingsAsync(master.Id, ct);
            foreach (var member in master.Modules.OrderBy(m => m.Code, StringComparer.Ordinal))
            {
                if (await modules.GetByIdAsync(member.ModuleId, includeChildren: true, ct) is not { } module) continue;
                var symbol = $"{master.Key}/{member.Code}";
                var book = ContributionCodeBook(module, $"{member.Code}.", $"{symbol}.", baseBindings, own, alias: !compare);
                var exported = await templates.ExportMembersAsync([module], _ => symbol, target, ct, book.Codes, includeInactive: true);
                if (exported.Warnings.Count > 0) retry.Add((views.Count, book.Codes));
                views.Add(new MasterView(master, member.Code, module, symbol, exported.Modules.Single(), exported.Names, book.OwnFields, book.OwnBlocks,
                    exported.FieldIds, book.Codes, exported.Warnings.Count > 0, exported.FieldWarnings));
            }
        }
        if (retry.Count == 0 || views.Count < 2) return views;
        var all = views.Select(v => v.Names).Aggregate(AppReportCodec.Names.Or);
        foreach (var (index, codes) in retry)
        {
            var v = views[index];
            var again = await templates.ExportMembersAsync([v.Source], _ => v.Symbol, target, ct, codes, includeInactive: true, external: all);
            views[index] = v with
            {
                Module = again.Modules.Single(), Names = again.Names, FieldIds = again.FieldIds,
                Warnings = again.Warnings.Count > 0, FieldWarnings = again.FieldWarnings
            };
        }
        return views;
    }

    /// <summary>
    /// 主檔模組上的代號：基本的用主檔名下的對照列、本應用程式的貢獻用自己名下的（含 /）；別人的貢獻與孤兒不匯出。
    /// 沒有對照列的選項退回 o_&lt;id&gt;，已佔用集合先放入基本代號，退回的代號不會和基本代號相同（§5.4 撞名第 3 點）。
    /// <paramref name="alias"/>（下載與匯出檔）：貢獻的欄位、選項代號撞到基本代號時改用別名（<see cref="AliasClashes"/>）。
    /// 升級比對傳 false，保留對照列的代號才對得上基準的項目。
    /// </summary>
    private static (ExportCodes Codes, Dictionary<long, string> OwnFields, Dictionary<long, string> OwnBlocks) ContributionCodeBook(
        Module module, string basePrefix, string ownPrefix, AppBindings master, AppBindings own, bool alias)
    {
        static Dictionary<long, string> Pick(IReadOnlyDictionary<string, long> names, string prefix, bool contributed) =>
            names.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal) && x.Key.Contains('/') == contributed)
                .GroupBy(x => x.Value).ToDictionary(g => g.Key, g => g.First().Key[prefix.Length..]);
        var ownFields = Pick(own.Fields, ownPrefix, true);
        var ownBlocks = Pick(own.Blocks, ownPrefix, true);
        var fields = Pick(master.Fields, basePrefix, false);
        if (alias) AliasClashes(ownFields, fields.Values);
        foreach (var (id, code) in ownFields) fields[id] = code;
        var blocks = Pick(master.Blocks, basePrefix, false);
        foreach (var (id, code) in ownBlocks) blocks[id] = code;
        var options = Pick(master.Options, basePrefix, false);
        var ownOptions = Pick(own.Options, ownPrefix, true);
        if (alias) AliasClashes(ownOptions, options.Values);
        foreach (var (id, code) in ownOptions) options[id] = code;
        var taken = options.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var o in module.Blocks.SelectMany(b => b.Fields).Where(f => fields.ContainsKey(f.Id)).SelectMany(f => f.Options))
        {
            if (options.ContainsKey(o.Id)) continue;
            var candidate = $"o_{o.Id}";
            for (var i = 2; !taken.Add(candidate); i++) candidate = $"o_{o.Id}_{i}";
            options[o.Id] = candidate;
        }
        var excluded = module.Blocks.SelectMany(b => b.Fields).Select(f => f.Id).Where(id => !fields.ContainsKey(id)).ToHashSet();
        return (new ExportCodes(fields, blocks, options, excluded), ownFields, ownBlocks);
    }

    /// <summary>
    /// 套件裡貢獻的代號不能和主檔基本代號相同、彼此也不能重複（匯入驗證會退回）。基本欄位升格後舊的貢獻欄位仍在資料庫（升級只新增不刪除），
    /// 兩邊代號就會一樣：撞到的貢獻代號依 Id 順序改成 &lt;代號&gt;_2、_3…（避開所有原代號），同一個資料庫每次匯出結果相同。
    /// </summary>
    private static void AliasClashes(Dictionary<long, string> own, IEnumerable<string> reserved)
    {
        var taken = reserved.ToHashSet(StringComparer.Ordinal);
        var originals = own.Values.ToHashSet(StringComparer.Ordinal);
        var clashes = own.OrderBy(x => x.Key).Where(x => !taken.Add(x.Value)).ToList();
        foreach (var (id, code) in clashes)
            for (var i = 2; ; i++)
            {
                var suffix = $"_{i}";
                var candidate = code[..Math.Min(code.Length, MaxCodeLength - suffix.Length)] + suffix;
                if (originals.Contains(candidate) || !taken.Add(candidate)) continue;
                own[id] = candidate;
                break;
            }
    }

    /// <summary>套件欄位與選項代號的長度上限（格式限制，同 <see cref="AppPackageValidator"/> 的代號格式）。</summary>
    private const int MaxCodeLength = 40;

    /// <summary>
    /// 從資料庫重建一筆貢獻（§9）：本應用程式名下的區塊與欄位（含設計器加在它區塊裡的、停用的），反映客戶事後的修改；
    /// 權限只帶它自己授予的（Dynamic_AppGrant 來源為它），欄位例外只帶它的欄位、它的群組。沒有任何貢獻時回 null。
    /// </summary>
    private async Task<AppContribution?> ContributionOfAsync(
        App app, MasterView view, Func<long, string> groupCode, List<string> warnings, CancellationToken ct)
    {
        var grants = (await shared.ListGrantsAsync(view.Source.Id, ct)).Where(g => g.SourceKind == GrantSource.App && g.AppId == app.Id).ToList();
        // 主檔基本欄位的收緊（pb0）：帶來源列自己的值，不是有效值（有效值可能混入別的來源）；管理員改過的那一對來源已清掉，自然不匯出
        var restricted = (await shared.ListFieldRestrictionsOfAppAsync(app.Id, view.Source.Id, ct)).Where(r => r.SourceKind == GrantSource.App).ToList();
        // 只授予權限、沒有欄位的貢獻（例如客戶開發對聯絡人）也要匯出，否則換庫後它的群組沒有權限
        if (view.OwnFields.Count == 0 && view.OwnBlocks.Count == 0 && grants.Count == 0 && restricted.Count == 0) return null;
        // 依欄位 Id 判定歸屬：比對模式下基本欄位和舊的貢獻欄位代號可能相同，不能用代號挑
        var fields = view.Module.Blocks.SelectMany(b => b.Fields).Where(f => view.OwnFields.ContainsKey(view.FieldIds[f])).ToList();
        var exportedIds = fields.Select(f => view.FieldIds[f]).ToHashSet();
        foreach (var f in view.Source.Blocks.SelectMany(b => b.Fields)
                     .Where(f => view.OwnFields.ContainsKey(f.Id) && !exportedIds.Contains(f.Id)))
            warnings.Add(Text(MessageText.ExportContributionFieldSkipped, f.LabelI18n.Resolve(requestLocale.Current)));
        // 欄位有匯出、設定被拿掉的也要回報（#268）；主檔基本欄位的不列，那些屬於主檔自己的匯出
        warnings.AddRange(fields.SelectMany(f => (view.FieldWarnings.GetValueOrDefault(view.FieldIds[f]) ?? []).Distinct()));
        var (blockId, blockCode) = view.OwnBlocks.Count > 0 ? (view.OwnBlocks.First().Key, view.OwnBlocks.First().Value) : (0L, "main");
        var block = view.Source.Blocks.FirstOrDefault(b => b.Id == blockId);
        var groups = grants.Select(g => g.GroupId).ToHashSet();
        var access = new List<AppFieldAccess>();
        foreach (var p in (await permissions.LoadModuleRowsAsync(view.Source, ct)).FieldPermissions)
            if (view.OwnFields.ContainsKey(p.FieldId) && groups.Contains(p.GroupId) && view.Names.Field(p.FieldId) is { } symbol)
                access.Add(new AppFieldAccess(symbol, groupCode(p.GroupId), p.Access));
        foreach (var r in restricted.OrderBy(r => r.FieldId).ThenBy(r => r.GroupId))
            if (view.Names.Field(r.FieldId) is { } symbol)
                access.Add(new AppFieldAccess(symbol, groupCode(r.GroupId), r.Access));
        return new AppContribution(view.Master.Key, view.MemberCode,
            new AppContributionBlock(blockCode, block?.LabelI18n ?? app.NameI18n), fields,
            GrantPermissions(grants, groupCode, MessageText.ExportContributionScopeNarrowed, view.Symbol, warnings), access);
    }

    /// <summary>
    /// 權限來源記錄（一個動作一列）組回套件的群組權限。套件一個群組只有一個範圍：各動作範圍不同時取最窄的（只收緊，不放寬）並警告。
    /// </summary>
    private List<TemplatePermission> GrantPermissions(
        IEnumerable<AppGrant> grants, Func<long, string> groupCode, string scopeNarrowedKey, string scopeOwner, List<string> warnings)
    {
        var result = new List<TemplatePermission>();
        foreach (var g in grants.GroupBy(x => x.GroupId).OrderBy(g => g.Key))
        {
            var actions = g.Select(x => x.Action).ToHashSet();
            var scope = g.Min(x => x.Scope);
            var code = groupCode(g.Key);
            if (g.Select(x => x.Scope).Distinct().Count() > 1)
                warnings.Add(Text(scopeNarrowedKey, scopeOwner, code));
            result.Add(new TemplatePermission(code, new PermissionService.Data.PrivilegesDto(
                actions.Contains(PermissionAction.Read), actions.Contains(PermissionAction.Add), actions.Contains(PermissionAction.Edit),
                actions.Contains(PermissionAction.Delete), actions.Contains(PermissionAction.PrintExport), actions.Contains(PermissionAction.Pricing),
                actions.Contains(PermissionAction.Approve)), scope));
        }
        return result;
    }

    /// <summary>
    /// 匯出用的代號：有對照列的欄位、區塊、選項用開啟時的代號；沒有的（開啟後客戶新增）退回 f_／b_／o_ 加 Id。
    /// 每個模組只有一份避撞對照：先登記所有保留的原始代號，回退代號撞到就加 _2、_3，欄位定義與所有引用共用同一份。
    /// </summary>
    internal static ExportCodes ExportCodeBook(
        List<Module> members, Dictionary<long, string> codeOfModule, AppBindings bindings, HashSet<long> excluded)
    {
        var fields = new Dictionary<long, string>();
        var blocks = new Dictionary<long, string>();
        var options = new Dictionary<long, string>();
        foreach (var m in members)
        {
            var prefix = codeOfModule[m.Id] + ".";
            string Rest(string name) => name[prefix.Length..];
            var fieldList = m.Blocks.SelectMany(b => b.Fields).ToList();
            var boundField = bindings.Fields.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(x => x.Value, x => Rest(x.Key));
            var boundBlock = bindings.Blocks.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(x => x.Value, x => Rest(x.Key));
            var boundOption = bindings.Options.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(x => x.Value, x => Rest(x.Key));

            Assign(fieldList.Select(f => f.Id), boundField, "f_", fields);
            Assign(m.Blocks.Select(b => b.Id), boundBlock, "b_", blocks);
            Assign(fieldList.SelectMany(f => f.Options.Select(o => o.Id)), boundOption, "o_", options);
        }
        return new ExportCodes(fields, blocks, options, excluded);

        static void Assign(IEnumerable<long> ids, Dictionary<long, string> bound, string fallbackPrefix, Dictionary<long, string> target)
        {
            var list = ids.ToList();
            var taken = list.Where(bound.ContainsKey).Select(id => bound[id]).ToHashSet(StringComparer.Ordinal);
            foreach (var id in list)
            {
                if (bound.TryGetValue(id, out var code)) { target[id] = code; continue; }
                var candidate = $"{fallbackPrefix}{id}";
                for (var i = 2; !taken.Add(candidate); i++) candidate = $"{fallbackPrefix}{id}_{i}";
                target[id] = candidate;
            }
        }
    }

    private async Task<List<AppLedger>> ExportLedgersAsync(
        List<Module> members, Dictionary<long, string> codeOf, AppReportCodec.Names names, List<string> warnings, CancellationToken ct)
    {
        var result = new List<AppLedger>();
        foreach (var l in (await ledgers.ListAsync(ct)).OrderBy(l => l.ModuleId))
        {
            if (members.FirstOrDefault(m => m.Id == l.ModuleId) is not { } module) continue;   // 不屬於這個應用程式
            var (ledger, errors) = AppEffectsCodec.ToPackage(l, codeOf[module.Id], names, id => codeOf.GetValueOrDefault(id));
            if (ledger is null) warnings.Add(Text(MessageText.ExportLedgerSkipped, codeOf[module.Id], Reasons(errors)));
            else result.Add(ledger);
        }
        return result;
    }

    private async Task<List<AppEvent>> ExportEventsAsync(
        List<Module> members, Dictionary<string, string> keyToCode, AppReportCodec.Names names, Func<long, string?> groupCode, List<string> warnings,
        HashSet<string> excluded, CancellationToken ct)
    {
        var result = new List<AppEvent>();
        foreach (var e in (await events.ListAsync(ct)).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (excluded.Contains(e.Key)) continue;
            if (members.FirstOrDefault(m => m.Id == e.SourceModuleId) is not { } source) continue;
            var (package, errors) = AppEffectsCodec.ToPackage(e, source, key => keyToCode.GetValueOrDefault(key), names,
                key => members.FirstOrDefault(m => m.Key == key), groupCode);
            if (package is null) warnings.Add(Text(MessageText.ExportEventSkipped, e.Key, Reasons(errors)));
            else result.Add(package);
        }
        // 沖銷效果指向的事件沒匯出時，套件重新匯入會被拒：連同它一起不匯出，直到穩定
        for (bool changed = true; changed;)
        {
            changed = false;
            var codes = result.Select(e => e.Code).ToHashSet();
            foreach (var e in result.Where(e => e.Effects.Any(x => x.OfEvent is { } of && !codes.Contains(of))).ToList())
            {
                warnings.Add(Text(MessageText.ExportEventReversalSkipped, e.Code));
                result.Remove(e);
                changed = true;
            }
        }
        return result;
    }

    /// <summary>成員模組上的檢查，加上這個應用程式裝在共用主檔上的（用主檔符號）；手動建在主檔上的、別的應用程式裝的不匯出。</summary>
    private async Task<List<AppCheck>> ExportChecksAsync(
        List<Module> members, Dictionary<long, string> codeOf, IReadOnlyDictionary<long, string> masterTargets, IReadOnlySet<string> ownedOnMasters,
        AppReportCodec.Names names, List<string> warnings,
        HashSet<string> excluded, CancellationToken ct)
    {
        var result = new List<AppCheck>();
        foreach (var c in (await checks.ListAsync(ct)).OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            if (excluded.Contains(c.Key)) continue;
            var code = members.Any(m => m.Id == c.ModuleId) ? codeOf[c.ModuleId] : ownedOnMasters.Contains(c.Key) ? masterTargets.GetValueOrDefault(c.ModuleId) : null;
            if (code is null) continue;
            var (package, errors) = AppEffectsCodec.ToPackage(c, code, names);
            if (package is null) warnings.Add(Text(MessageText.ExportCheckSkipped, c.Key, Reasons(errors)));
            else result.Add(package);
        }
        return result;
    }

    /// <summary>
    /// 任務規則：成員模組上手動建的與本應用程式裝的匯出（用模組代號）；主檔模組上只匯出這個應用程式開啟時裝的（AppId 相同，用主檔符號），
    /// 手動建在主檔上的、別的應用程式裝的不匯出。引用了表達不了的欄位或選項的規則不匯出並警告。
    /// </summary>
    private async Task<List<AppTaskRule>> ExportTaskRulesAsync(
        App app, bool isMaster, List<Module> members, Dictionary<long, string> codeOf, IReadOnlyDictionary<long, string> masterTargets,
        AppReportCodec.Names names, List<string> warnings, CancellationToken ct)
    {
        if (isMaster)
        {
            // 主檔套件不收任務規則（格式 7）：手動建在主檔上的留在資料庫，不寫進檔案；使用者應用程式裝的屬於那個應用程式
            foreach (var m in members)
                if ((await taskRules.ListByModuleAsync(m.Id, ct)).Any(r => r.AppId is null || r.AppId == app.Id))
                {
                    warnings.Add(Text(MessageText.ExportMasterTaskRulesOmitted));
                    break;
                }
            return [];
        }
        var result = new List<AppTaskRule>();
        var sources = members.Select(m => (m.Id, Code: codeOf[m.Id], OwnOnly: false))
            .Concat(masterTargets.Select(t => (Id: t.Key, Code: t.Value, OwnOnly: true)));
        foreach (var (moduleId, code, ownOnly) in sources)
            foreach (var r in await taskRules.ListByModuleAsync(moduleId, ct))
            {
                // 別的應用程式裝的（主檔模組上）一律不算；手動建的只在成員模組上算
                if (r.AppId is { } owner ? owner != app.Id : ownOnly) continue;
                var (rule, errors) = AppTaskRuleCodec.ToPackage(r, code, names);
                if (rule is null) warnings.Add(Text(MessageText.ExportTaskRuleSkipped, r.Key, Reasons(errors)));
                else result.Add(rule);
            }
        return result.OrderBy(r => r.Code, StringComparer.Ordinal).ToList();
    }

    private async Task<List<AppPrintTemplate>> ExportPrintTemplatesAsync(
        List<Module> members, Dictionary<long, string> codeOfModule, Dictionary<string, string> keyToCode,
        AppReportCodec.Names names, List<string> warnings, CancellationToken ct)
    {
        var result = new List<AppPrintTemplate>();
        foreach (var m in members.Where(m => !DynamicModules.Domain.Modules.ModuleRelations.IsDetail(m)))
        {
            var module = codeOfModule[m.Id];
            foreach (var t in await printTemplates.ListByModuleAsync(m.Id, ct))
            {
                var converted = AppPrintCodec.ToPackage(t.Body, module, key => keyToCode.GetValueOrDefault(key), names.Field);
                if (converted.Body is null)
                {
                    warnings.Add(Text(MessageText.ExportPrintModuleOutside, module, t.Key));
                    continue;
                }
                foreach (var field in converted.Dropped.Distinct())
                    warnings.Add(Text(MessageText.ExportPrintFieldDropped, module, t.Key, field));
                result.Add(new AppPrintTemplate(module, t.Key, t.NameI18n, t.Active, converted.Body));
            }
        }
        return result;
    }

    private List<AppWorkflow> ExportWorkflows(
        List<Module> members, Dictionary<long, string> codeOf, AppReportCodec.Names names, Func<long, string> groupCode, List<string> warnings,
        List<MessageRef> emptyEditGroups)
    {
        var result = new List<AppWorkflow>();
        foreach (var m in members.Where(m => m.Workflow is not null))
        {
            var w = m.Workflow!;
            var module = codeOf[m.Id];
            var status = names.Field(w.StatusFieldId);
            string? Option(long id) => names.Option(w.StatusFieldId, id);
            // 可修改群組是空清單的狀態（gr1 P2-02）：以來源模組實際的狀態機為準，在流程因任何原因被省略（含共用主檔不帶流程）之前記下，
            // 由下載匯出整份拒絕（套件不收空清單、也不能退回「全部人」）
            var statusOptions = m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == w.StatusFieldId)?.Options ?? [];
            foreach (var s in w.States.Where(s => s.EditGroupIds is { Count: 0 }))
                emptyEditGroups.Add(MessageRef.Of(MessageText.ExportStateEditGroupsEmpty, m.NameI18n,
                    (object?)statusOptions.FirstOrDefault(o => o.Id == s.OptionId)?.LabelI18n ?? s.OptionId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (status is null || Option(w.InitialOptionId) is not { } initial || w.States.Any(s => Option(s.OptionId) is null)
                || w.Transitions.Any(t => Option(t.From) is null || Option(t.To) is null))
            {
                warnings.Add(Text(MessageText.ExportWorkflowSkipped, module));
                continue;
            }
            // 自動轉移照原樣輸出（s2e §4.9、§5.1）；引用的明細或欄位不在本積木包時省略
            // 表頭條件（s3c K-05）不輸出 lines、match
            AppAutoTransition? AutoOf(AutoTransitionRule? r) =>
                r is null || names.Field(r.FieldId) is not { } f ? null
                : r.LinesModuleId is { } linesId && !codeOf.ContainsKey(linesId) ? null
                : new AppAutoTransition(r.LinesModuleId is { } lid ? codeOf[lid] : null, r.OnHeader ? null : r.Match, f, r.Op,
                    r.CompareFieldId is { } c ? new AppAutoCompare(names.Field(c)) : new AppAutoCompare(null, r.CompareValue));
            // 可修改的群組（gr1 §5.3）轉回群組代號；空清單已在上面記下
            result.Add(new AppWorkflow(module, status[(module.Length + 1)..], initial,
                w.States.Select(s => new AppWorkflowState(Option(s.OptionId)!, s.ReadOnly, s.Editable ? true : null, s.Cancelled ? true : null, s.LocksDownstream ? true : null, AppWorkflowState.AmendingJson(s.Amending),
                    s.EditGroupIds?.Select(groupCode).ToList())).ToList(),
                w.Transitions.Select(t => new AppWorkflowTransition(Option(t.From)!, Option(t.To)!, t.GroupIds.Select(groupCode).ToList(),
                    t.Approval is { Required: true } a ? new AppTransitionApproval(true, a.NoMatch == ApprovalNoMatch.Direct ? ApprovalNoMatch.Direct : null) : null,
                    AutoOf(t.Auto))).ToList()));
        }
        return result;
    }

    /// <summary>
    /// 整合段照開啟時存的宣告匯出；唯一照現值的是整合轉換的允許超轉比例（超轉容許設計 D-08：比例屬於客戶）。
    /// 沒安裝、已刪除或同代號但不屬於整合（不在 <paramref name="installed"/>）的轉換用宣告值；兩種來源都只在大於 0 時寫出（D-11）。
    /// </summary>
    /// <param name="installed">屬於整合的轉換（代碼 → 快照裡的實體）。</param>
    private static List<AppIntegrationDecl> ExportIntegrations(App app, IReadOnlyDictionary<string, Conversion> installed)
    {
        var result = new List<AppIntegrationDecl>();
        foreach (var decl in IntegrationRegistry.Readable(app))
        {
            if (decl.Conversions is not { } list)
            {
                result.Add(decl);
                continue;
            }
            var current = new List<AppConversion>();
            foreach (var c in list)
            {
                if (c.Lines is not { } lines)
                {
                    current.Add(c);
                    continue;
                }
                var percent = installed.TryGetValue(c.Code, out var stored)
                    ? stored.Definition.Lines?.TolerancePercent
                    : lines.TolerancePercent;
                current.Add(c with { Lines = lines with { TolerancePercent = percent > 0 ? percent : null } });
            }
            result.Add(decl with { Conversions = current });
        }
        return result;
    }

    /// <param name="masterTargets">應用程式用到的主檔模組 Id → 主檔符號：目標是它們的轉換照樣匯出（§4.5），來源仍必須是成員。</param>
    /// <param name="candidates">不屬於整合的轉換（屬於整合的由整合宣告匯出）。</param>
    private List<AppConversion> ExportConversions(
        App app, IEnumerable<Conversion> candidates, List<Module> members, Dictionary<long, string> codeOf,
        IReadOnlyDictionary<long, string> masterTargets, AppReportCodec.Names names, List<string> warnings)
    {
        var result = new List<AppConversion>();
        var byKey = members.ToDictionary(m => m.Key);
        var declared = IntegrationRegistry.Readable(app)
            .SelectMany(d => d.Conversions ?? []).Select(x => x.Code).ToHashSet();
        // 整合建立的轉換屬於 integrations 宣告（pb1 TD-06），不進一般 conversions
        foreach (var c in candidates.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            var source = members.FirstOrDefault(m => m.Id == c.SourceModuleId);
            var target = members.FirstOrDefault(m => m.Id == c.TargetModuleId);
            var targetCode = target is not null ? codeOf[target.Id] : masterTargets.GetValueOrDefault(c.TargetModuleId);
            if (source is null || targetCode is null) continue; // 不屬於這個應用程式
            // 整合宣告用掉的代號放不進一般 conversions（匯入驗證會判代碼重複）：不匯出並告知（#198）
            if (declared.Contains(c.Key))
            {
                warnings.Add(Text(MessageText.ExportConversionCodeInIntegration, c.Key));
                continue;
            }
            var d = c.Definition;
            var states = d.SourceStates.Select(s => source.Workflow is { } w ? names.Option(w.StatusFieldId, s) : null).ToList();
            AppCopy? Copy(FillMapping x) => names.Field(x.From) is { } from && names.Field(x.To) is { } to ? new AppCopy(from, to) : null;
            var header = names.Field(d.Header.SourceFieldId);
            var headerCopy = d.Header.Copy.Select(Copy).ToList();
            // 固定值：欄位用限定名（目標是主檔時為主檔符號），選項用該欄位的選項代號
            var fixedValues = d.Header.Set?.Select(x => names.Field(x.FieldId) is { } to && names.Option(x.FieldId, x.OptionId) is { } option
                ? new AppConversionSet(to, option) : null).ToList();
            // 表頭一致欄位（s2g2 C-18）：目標表頭的限定欄位名；有值才寫出
            var same = d.Header.Same?.Select(names.Field).ToList();
            AppConversionLines? lines = null;
            var ok = header is not null && headerCopy.All(x => x is not null) && states.All(s => s is not null)
                     && (fixedValues is null || fixedValues.All(x => x is not null)) && (same is null || same.All(x => x is not null));
            if (ok && d.Lines is { } l)
            {
                var sm = byKey.GetValueOrDefault(l.SourceModuleKey);
                var tm = byKey.GetValueOrDefault(l.TargetModuleKey);
                var trace = names.Field(l.SourceLineFieldId);
                var qty = Copy(l.Quantity);
                var copies = l.Copy.Select(Copy).ToList();
                // 明細條件：via、條件欄位用限定名（主檔欄位是主檔符號），選項用條件欄位的選項代號
                AppConversionWhere? WhereOf(ConversionLineWhere w)
                {
                    var via = w.ViaFieldId is { } viaId ? names.Field(viaId) : null;
                    var field = names.Field(w.FieldId);
                    var codes = w.OptionIds.Select(o => names.Option(w.FieldId, o)).ToList();
                    return (w.ViaFieldId is null || via is not null) && field is not null && codes.All(x => x is not null)
                        ? new AppConversionWhere(via, field, codes.OfType<string>().ToList()) { OnEmpty = w.OnEmpty } : null;
                }
                var where = l.Where is { } lw ? WhereOf(lw) : null;
                var anyOf = l.AnyOf?.Select(WhereOf).ToList();   // s3c K-11
                var fulfills = l.FulfillsFieldId is { } fulfillsId ? names.Field(fulfillsId) : null;   // s2e D-F4：有值才寫出
                // 分組與表頭彙總（s4p1 K-01）：欄位用限定名（主檔欄位是主檔符號），有值才寫出
                var groupBy = l.GroupBy?.Select(g => g.Row == true ? new AppConversionGroup { Row = true }
                    : (g.ViaFieldId is null || names.Field(g.ViaFieldId.Value) is not null) && g.FieldId is { } gf && names.Field(gf) is { } gfn
                      && g.To is { } gt && names.Field(gt) is { } gtn
                        ? new AppConversionGroup(gfn, gtn, g.ViaFieldId is { } gv ? names.Field(gv) : null) : null).ToList();
                var fromLines = l.HeaderFromLines?.Select(a => names.Field(a.From) is { } af && names.Field(a.To) is { } at
                    ? new AppConversionAggregate(a.Fn, af, at) : null).ToList();
                // 子表複製（D-109）：子表模組、對應欄位、追溯欄位都要匯得出
                AppConversionSubLines? subLines = null;
                if (l.SubLines is { } sl && byKey.GetValueOrDefault(sl.SourceModuleKey) is { } ssm && byKey.GetValueOrDefault(sl.TargetModuleKey) is { } stm)
                {
                    var subCopies = sl.Copy.Select(Copy).ToList();
                    var subTrace = sl.SourceFieldId is { } st ? names.Field(st) : null;
                    var subQty = sl.Quantity is { } sq ? Copy(sq) : null;
                    if (subCopies.All(x => x is not null) && (sl.SourceFieldId is null || subTrace is not null) && (sl.Quantity is null || subQty is not null))
                        subLines = new AppConversionSubLines(codeOf[ssm.Id], codeOf[stm.Id], subCopies.OfType<AppCopy>().ToList(), subTrace) { Quantity = subQty };
                }
                if (sm is null || tm is null || trace is null || qty is null || copies.Any(x => x is null) || (l.Where is not null && where is null)
                    || anyOf?.Any(x => x is null) == true || groupBy?.Any(x => x is null) == true || fromLines?.Any(x => x is null) == true
                    || (l.FulfillsFieldId is not null && fulfills is null) || (l.SubLines is not null && subLines is null)) ok = false;
                else lines = new AppConversionLines(codeOf[sm.Id], codeOf[tm.Id], trace, qty, copies.OfType<AppCopy>().ToList(), where,
                    l.TolerancePercent > 0 ? l.TolerancePercent : null, fulfills) {
                        SubLines = subLines, AnyOf = anyOf?.OfType<AppConversionWhere>().ToList(),
                        GroupBy = groupBy?.OfType<AppConversionGroup>().ToList(), HeaderFromLines = fromLines?.OfType<AppConversionAggregate>().ToList(),
                        Limit = l.Limit   // s4p3 K-09：有寫才匯出
                    };   // D-11：0 與沒設不寫出
            }
            if (!ok)
            {
                warnings.Add(Text(MessageText.ExportConversionSkipped, c.Key));
                continue;
            }
            result.Add(new AppConversion(c.Key, c.NameI18n, c.Active, codeOf[source.Id], targetCode,
                states.OfType<string>().ToList(), new AppConversionHeader(header!, headerCopy.OfType<AppCopy>().ToList(),
                    fixedValues is { Count: > 0 } ? fixedValues.OfType<AppConversionSet>().ToList() : null,
                    same is { Count: > 0 } ? same.OfType<string>().ToList() : null), lines));
        }
        return result;
    }

    private async Task<List<AppPackageReport>> ExportReportsAsync(
        App app, AppReportCodec.Names names, Func<long, string> groupCode, List<string> warnings, CancellationToken ct)
    {
        var result = new List<AppPackageReport>();
        foreach (var link in app.Reports.OrderBy(r => r.Code, StringComparer.Ordinal))
        {
            if (await reports.GetAsync(link.ReportId, ct) is not { } report) continue;
            ReportDefinition definition;
            try { definition = ReportDefinition.Parse(report.DefinitionJson); }
            catch (System.Text.Json.JsonException)
            {
                warnings.Add(Text(MessageText.ExportReportUnreadable, report.NameI18n.Resolve(requestLocale.Current)));
                continue;
            }
            var (converted, codecErrors) = AppReportCodec.ToPackage(definition, names);
            if (converted is null)
            {
                warnings.Add(Text(MessageText.ExportReportSkipped, report.NameI18n.Resolve(requestLocale.Current), Reasons(codecErrors)));
                continue;
            }
            result.Add(new AppPackageReport(link.Code, report.NameI18n.Compacted(), report.Shares.Select(s => groupCode(s.GroupId)).ToList(), converted));
        }
        return result;
    }

    /// <summary>
    /// 下載用的套件：缺繁中的名稱補值並列警告（<see cref="AppExportNameFill"/>）。比對模式與主檔合併不走這裡，照資料庫原樣：
    /// 補了會把其他語系的字當成客戶改過的繁中（i3c 複審 N2）。
    /// </summary>
    public Exported FillNames(Exported exported)
    {
        var filled = AppExportNameFill.Apply(exported.Package, requestLocale.Current, messages);
        return exported with
        {
            Package = filled.Package, Warnings = [.. exported.Warnings, .. filled.Warnings], Errors = [.. exported.Errors, .. filled.Errors],
            NameFills = filled.Fills
        };
    }

    /// <summary>
    /// 套件的名稱一定要有繁中（格式規則），必填語系不含繁中時建的名稱可能沒有：補上退回鏈的值當繁中，其他語系照留，
    /// 匯出的套件才匯得回去（i3c 審查 🟡2）。退回鏈也找不到（只有沒安裝的語系）就取第一個有值的。
    /// </summary>
    internal static I18nText PackageName(I18nText name)
    {
        var compact = name.Compacted();
        if (compact.HasText(I18nText.FallbackLocale) || compact.Values.Count == 0) return compact;
        var fill = compact.Resolve(I18nText.FallbackLocale);
        compact.Set(I18nText.FallbackLocale, fill.Length > 0 ? fill : compact.Values.Values.First());
        return compact;
    }
}
