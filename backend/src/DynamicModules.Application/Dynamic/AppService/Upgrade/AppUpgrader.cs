using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AccountService.Commands.CreateGroup;
using DynamicModules.Application.Dynamic.AccountService.Data;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddBlock;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.FieldService.Commands.ReorderFields;
using DynamicModules.Application.Dynamic.FieldService.Commands.SetFieldStatus;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateBlock;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateField;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateOption;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.ModuleService.Commands.UpdateModule;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.ReportService.Commands.CreateReport;
using DynamicModules.Application.Dynamic.ReportService.Commands.SetReportShares;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Application.Dynamic.RuleService.Commands.SaveRules;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Commands.InstantiateTemplate;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Application.Dynamic.ViewService.Commands.CreateView;
using DynamicModules.Application.Dynamic.ViewService.Commands.UpdateView;
using DynamicModules.Application.Dynamic.ViewService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.AppService.Upgrade;

/// <summary>
/// 套用升級（套件更新設計 §8.3、§9，第一批）：在呼叫端的交易內先重算預覽比對 token，再依 §9.1 的順序用既有的設計器指令寫入，
/// 第一個失敗就停、回失敗，由外層整批回滾（§9.1 失敗處理）。最後換版號、基準整份換新版並記下這次的略過（§9.2）、寫稽核（§9.3）。
/// </summary>
public sealed class AppUpgrader(
    AppUpgradePreviewer previewer, IAppRepository apps, IModuleRepository modules, IPermissionRepository permissions,
    IListViewRepository views, IRecordRepository records, TemplateInstantiator instantiator, MasterSymbols symbols,
    AppDependencyChecker dependencies, ISender sender, IUnitOfWork uow, IBusinessTime time, AppResponseBuilder builder,
    RequestLocale requestLocale, AuditContext audit, IAuditLog auditLog, IMessageCatalog messages,
    IReportRepository reports, ReportDefinitionValidator reportValidator, ICurrentUser user, AppFlowUpgrader flowUpgrader,
    MasterLifecycle lifecycle, MasterGrants masterGrants, IAppPackageRepository packageRows, ISharedMasterRepository shared,
    Integrations.IntegrationReconciler integrations, IWorkSavepoints savepoints, MasterFieldRestrictions restrictions,
    AppPeriodLockInstaller periodLocks, RetiredFieldGuard retired, PlanService.PlanInstaller plans, UpgradeMasterGrants masterShares, UpgradeFieldMoves fieldMoves)
{
    private static readonly IReadOnlyDictionary<string, long> None = new Dictionary<string, long>();

    public async Task<ServiceResult> ApplyAsync(string key, UpgradeApplyBody body, CancellationToken ct)
    {
        // 套件內容只要求繁中，不跟政策 locale.requiredText（判斷 12）
        using var packageText = PackageTextScope.Begin();
        // 0. 重算 token（交易內、任何寫入之前；PostgreSQL 交易的第一個陳述式已取全庫寫入鎖，§8.3）
        var built = await previewer.BuildAsync(key, new UpgradeBody(body.GroupMap, body.ModuleKeys, body.MasterGroupMap), ct);
        if (built.Failure is { } failure) return failure;
        var (app, preview, mine) = (built.App!, built.Preview!, built.Mine);
        // 409 帶代碼讓畫面分辨（§8.3）：token 不符才重新預覽；擋下的附預覽重畫；其他 409（設計器指令）只顯示訊息
        if (body.Token != preview.Token) return ServiceResult.Conflict(AppMessages.UpgradeStale, AppMessages.UpgradeStaleCode);
        if (!preview.CanApply || (mine?.Context is null && built.Masters.Count == 0) || (mine is not null && built.Candidate is null))
            return ServiceResult.ConflictWith(AppMessages.UpgradeBlocked, preview, AppMessages.UpgradeBlockedCode);

        // 勾選的驗證（§8.3、§6.5、T35）：不在清單、不能套用、相依沒勾 → 400；主檔的鍵前面加 masters.<主檔 id>
        var selected = body.Items.ToHashSet(StringComparer.Ordinal);
        var masterSelected = built.Masters.ToDictionary(m => m.Master.Key,
            m => (body.Masters.GetValueOrDefault(m.Master.Key) ?? []).ToHashSet(StringComparer.Ordinal));
        bool Has(string dep, HashSet<string> own) => dep.StartsWith("master:", StringComparison.Ordinal)
            ? dep.IndexOf('/') is var slash and > 0 && masterSelected.TryGetValue(dep["master:".Length..slash], out var set) && set.Contains(dep[(slash + 1)..])
            : own.Contains(dep);
        var errors = new Dictionary<string, string[]>();
        void Check(string prefix, IReadOnlyList<UpgradeItemResponse> items, HashSet<string> chosenIds)
        {
            var listed = items.ToDictionary(i => i.Id);
            foreach (var id in chosenIds)
            {
                if (!listed.TryGetValue(id, out var item)) errors[$"{prefix}items.{id}"] = [AppMessages.UpgradeItemUnknown];
                else if (!item.Applicable) errors[$"{prefix}items.{id}"] = [AppMessages.UpgradeItemNotApplicable];
                else if (item.DependsOn.Where(d => !Has(d, chosenIds)).ToList() is { Count: > 0 } missing)
                    errors[$"{prefix}items.{id}"] = [AppMessages.UpgradeItemMissingDependency(string.Join("、", missing))];
            }
        }
        foreach (var id in body.Masters.Keys.Where(k => !masterSelected.ContainsKey(k))) errors[$"masters.{id}"] = [AppMessages.UpgradeItemUnknown];
        foreach (var m in built.Masters) Check($"masters.{m.Master.Key}.", m.Comparison.Items, masterSelected[m.Master.Key]);
        Check("", mine?.Items ?? [], selected);
        if (errors.Count > 0) return ServiceResult.Invalid(errors);

        // 整個升級請求是一個批次：各整合的來源同步、重算與自動轉移都做完，才統一檢查一次（s2e §4.9，複審 R9）。
        // 從套第一個項目之前就開（ac2r 設計 §18）：加總來源的公式先改、上下限與檢查後改，重算與判斷要等最終設定。
        // 記下現在啟用中的欄位：這次新增或重新啟用的欄位沒有升級前的值（停用期間不更新），判斷有沒有變差時要另外推算
        var existingFields = (await modules.ListWithFieldsAsync(ct)).SelectMany(m => m.Blocks).SelectMany(b => b.Fields)
            .Where(f => f.Status == FieldStatus.Active).Select(f => f.Id).ToHashSet();
        using var batch = integrations.BeginRecomputeBatch(existingFields);
        // 1–2. 共用主檔先套（被依賴的在前），之後才是應用程式（§9.1）；只有主檔有新版時應用程式的版號、基準不變（T55）
        var warnings = new List<string>();
        var (masterApplied, masterSkipped) = (0, 0);
        foreach (var m in built.Masters)
        {
            // T56 的主檔段（主檔沒有新版、只列上次略過的）沒勾就不動：不寫 0 項的稽核、不換 RowVersion
            if (m.SkippedOnly && masterSelected[m.Master.Key].Count == 0) continue;
            var own = new List<string>();
            var done = await ApplyOneAsync(m.Master, m.Comparison, m.Source, masterSelected[m.Master.Key], new Dictionary<string, string>(), own, ct,
                skippedOnly: m.SkippedOnly);
            // 主檔的警告加主檔 id 前綴，同預覽
            warnings.AddRange(own.Select(w => $"{m.Master.Key}: {w}"));
            if (done.Failure is { } f) return f;
            masterApplied += done.Applied;
            masterSkipped += done.Skipped;
        }
        IReadOnlyList<(string AppKey, string Code)> touched = [];
        IReadOnlyList<Integrations.IntegrationReconciler.Borrower> borrowers = [];
        IReadOnlyList<GroupMap.MasterNotApplied> notApplied = [];
        if (mine?.Context is not null)
        {
            var done = await ApplyOneAsync(app, mine, built.Candidate!, selected, body.ModuleKeys, warnings, ct, masterApplied, masterSkipped: masterSkipped);
            if (done.Failure is { } f) return f;
            touched = done.Integrations ?? [];
            borrowers = done.Borrowers ?? [];
            notApplied = done.MasterNotApplied ?? [];
        }
        else
        {
            app.TouchRowVersion();
            WriteAudit(app, app.PackageVersion, [], masterSkipped, [], masterApplied);
            await uow.CommitAsync(ct);
        }
        // 主檔的權限來源有變（新模組、新貢獻），重算有效值（§9.1 第 7 步）
        if (built.Masters.Count > 0 || selected.Any(i => i.Contains('/'))) await lifecycle.RecomputeAsync(ct);
        // 11. 調和（T52）：主檔與應用程式都套完、最後一次 CommitAsync 之後，只調和這次動到的整合；失敗只進 warnings，不讓套用失敗。
        // 每次包一層 savepoint，失敗回滾到它再記警告：PostgreSQL 交易裡的資料庫錯誤會讓整個交易失效，不回滾就連前面的套用一起丟（審查 S4）
        foreach (var (appKey, code) in touched) await GuardedAsync(code, () => integrations.ReconcileAsync(ct, (appKey, code)));
        // 沒勾、但引用的欄位換了整合宣告的（#557）：等上面都裝好才改接——新來源可能到調和才安裝、建出欄位
        foreach (var borrower in borrowers) await GuardedAsync(borrower.Code, () => integrations.FollowAsync(borrower, ct));
        async Task GuardedAsync(string code, Func<Task<List<string>>> run)
        {
            var savepoint = await savepoints.CreateAsync(ct);
            try
            {
                warnings.AddRange(await run());
                await savepoint.ReleaseAsync(ct);
            }
            // 自動轉移失敗不在這裡吞（s2e §4.9，T-B2(15)）：交最外層 TransactionBehavior 整筆回滾並回 409
            catch (Exception ex) when (ex is not OperationCanceledException and not WorkflowService.Auto.AutoTransitionFailedException)
            {
                await savepoint.RollbackAsync(ct);
                warnings.Add($"integration {code}: {ex.Message}");
            }
        }
        await batch.CompleteAsync(ct);
        // 12. 這次退役的欄位（主檔與應用程式累積）不能仍被最終生效的事件、檢查、分錄讀取或寫入（審查 P1-06、N5、N6）：
        // 所有套用、整合調和（含暫停後重新啟用的事件與檢查）、重算批次都做完、交易提交前判一次；不符回 400，整筆升版回滾
        if (await retired.RejectAsync(ct) is { } retiredInUse) return retiredInUse;
        // 回滾會清掉 change tracker，回應用重新讀的應用程式
        if (touched.Count + borrowers.Count > 0) app = (await apps.GetByKeyAsync(app.Key, ct))!;
        return ServiceResult.Success(await builder.BuildAsync(app, withDependents: false, warnings, ct) with
        {
            MasterNotApplied = notApplied, FieldMoves = await fieldMoves.CompletedAsync(mine?.FieldMoves ?? [], ct)
        });
    }

    private sealed record Outcome(ServiceResult? Failure, int Applied, IReadOnlyList<(string AppKey, string Code)>? Integrations = null, int Skipped = 0,
        IReadOnlyList<Integrations.IntegrationReconciler.Borrower>? Borrowers = null, IReadOnlyList<GroupMap.MasterNotApplied>? MasterNotApplied = null);

    /// <summary>
    /// 套一份（應用程式或一份共用主檔）的比對結果（T55：以 Comparison 為參數，應用程式與每份主檔各呼叫一次）。
    /// 主檔：稽核另寫一筆 app.upgrade（目標是主檔、同一個請求），用內建新版升級時改寫合併副本（T38）。
    /// </summary>
    private async Task<Outcome> ApplyOneAsync(
        App app, AppUpgradePreviewer.Comparison mine, SourcedPackage candidate, HashSet<string> selected, IReadOnlyDictionary<string, string> moduleKeys,
        List<string> warnings, CancellationToken ct, int masterApplied = 0, bool skippedOnly = false, int masterSkipped = 0)
    {
        static Outcome Stop(ServiceResult r) => new(r, 0);
        var ctx = mine.Context!;
        var n = ctx.New;
        var lc = requestLocale.Current;
        var grants = new List<JsonObject>();
        var chosen = mine.Items.Where(i => selected.Contains(i.Id)).ToList();
        ServiceResult? failed;
        plans.Prepare(app, n);

        // 3. 群組：建立新群組的、而且這次勾選的項目用得到的才建（#95 S9），沒用到的當略過（基準也記略過）；
        // 負數暫代 id 換成真的（略過的不給權限，同開啟的 fail closed）
        (failed, var groupIds) = await CreateUsedGroupsAsync(ctx, mine, selected, lc, ct);
        if (failed is not null) return Stop(failed);

        // 現有的模組、欄位、選項、區塊（代號 → id），套件代號的寫法同比對模式匯出；貢獻的寫主檔符號（partner/partner.industry）
        var requirement = await dependencies.CheckRequirementsAsync(AppOpenPlanner.RequiresOf(n), ct);
        (failed, var masters) = await RequiredMastersAsync(n, ct);
        if (failed is not null) return Stop(failed);
        var masterSeeds = await symbols.SeedsAsync(masters, ct);
        var state = await LoadStateAsync(app, masterSeeds, ct);
        var external = new Dictionary<string, string>(requirement.ExternalModuleKeys);
        foreach (var (symbol, module) in masterSeeds.Modules) external[symbol] = module.Key;

        // 4–5. 新模組（實例化）、既有模組的新區塊、新欄位、新選項
        var newModules = chosen.Where(i => i.Section == "modules" && IsNew(ctx, i)).Select(i => i.Module!).ToHashSet(StringComparer.Ordinal);
        (failed, var newBlocks) = await AddNewBlocksAsync(app, n, ctx, chosen, state, ct);
        if (failed is not null) return Stop(failed);

        var (contributions, addedFields) = await CollectNewFieldsAsync(n, ctx, state, selected, newBlocks, warnings, lc, ct);

        // 貢獻（§9.6.2 貢獻，A42）：新貢獻建新區塊；既有貢獻的新欄位放進它的貢獻區塊。Prefix 是主檔符號、ModuleKey 是主檔模組
        var contributed = await CollectContributionsAsync(n, ctx, state, masterSeeds, selected, contributions, addedFields, warnings, lc, ct);

        if (newModules.Count > 0 || contributions.Count > 0)
            if ((failed = await InstantiateNewAsync(app, n, state, masterSeeds, newModules, newBlocks, contributions, moduleKeys, groupIds, external,
                    warnings, grants, ct)) is not null) return Stop(failed);

        // 新加的選項（既有欄位上的）放最後（T7）
        if ((failed = await AddNewOptionsAsync(app, n, ctx, chosen, state, ct)) is not null) return Stop(failed);
        await uow.CommitAsync(ct);

        // 之後的步驟（既有物件的修改、規則、檢視、報表）引用得到剛建好的東西
        state = await LoadStateAsync(app, masterSeeds, ct);
        if ((failed = await PlaceAddedFieldsAsync(addedFields, n, state, ct)) is not null) return Stop(failed);
        var map = TemplateInstantiator.MapFor(AppPackageAdapter.ToTemplate(n), external, Seeds(state, masterSeeds), state.Blocks);

        var (snapshotFailed, lookupBefore) = SnapshotLookupCycles(chosen, ctx, state);
        if (snapshotFailed is not null) return Stop(snapshotFailed);
        // 5. 既有的模組、區塊、欄位、選項：只寫「只有新版改」與勾選後的衝突屬性，客戶改的屬性保留（§6.3、§9.4）
        foreach (var item in chosen.Where(i => !IsNew(ctx, i)))
            if ((failed = await ApplyChangedItemAsync(app, item, n, ctx, state, map, ct)) is not null) return Stop(failed);
        // 5a. 查表相依的最終設定驗一次（#502）：逐欄套用時中間狀態可能有新舊版交錯的暫時循環，不在每欄擋，全部套完才看本次有沒有新增或擴大的循環
        if ((failed = await CheckLookupCyclesAsync(lookupBefore, lc, ct)) is not null) return Stop(failed);
        // 5b. 資料範圍依據：所有模組、欄位都到位後統一套（新模組與採用了 subject 的既有模組），不依模組代號順序（審查 r1 必修 3）
        if ((failed = await ApplySubjectsAsync(chosen, newModules, n, ctx, map, state, ct)) is not null) return Stop(failed);

        // 6. 規則組（勾了就整組換成新版，Q7）、共用檢視
        if ((failed = await SaveRulesAndViewsAsync(chosen, newModules, n, ctx, state, map, ct)) is not null) return Stop(failed);

        // 7. 既有模組上新欄位、新選項附帶的欄位例外與選項範圍（Q12）：從現有權限列出發加上去，既有列一筆都不改
        if ((failed = await AttachPermissionsAsync(n, state, contributions, chosen.Where(i => IsNew(ctx, i)).ToList(), groupIds, grants, ct)) is not null) return Stop(failed);
        // 主檔的權限先算好哪些可以給，再寫（#570）；貢獻欄位先標限定可見，還沒標的欄位誰都看得到，會算成原本就有
        await RestrictNewFieldsAsync(contributed, state, ct);
        var shares = await masterShares.PlanAsync(app, ctx, mine.KnownMasters, mine.Items, selected, contributed, masterSeeds, state.Fields, groupIds, ct);
        await ContributionGrantsAsync(app, contributed, shares, state, groupIds, grants, ct);
        // 7b. 主檔基本欄位的收緊（pb0）：獨立的套用途徑，不依附新增欄位；勾選的才寫，新貢獻帶的一起寫
        if ((failed = await BaseFieldRestrictionsAsync(app, n, ctx.N, ctx.PackageGroups, chosen, contributed, shares, masterSeeds, groupIds, grants, ct)) is not null)
            return Stop(failed);

        // 8. T31：狀態機第一趟 → 分錄 → 事件 → 檢查 → 簽核流程 → 狀態機第二趟 → 轉換 → 列印範本 → 報表 → 任務規則
        if ((failed = await ApplyFlowsAndReportsAsync(app, chosen, n, ctx, state, map, masterSeeds, groupIds, newModules, lc, warnings, ct)) is not null)
            return Stop(failed);

        // 9. 整合：已安裝的改安裝項目並登記、換宣告、補列；這一步不調和（T40、T52）
        var touched = new List<(string AppKey, string Code)>();
        var borrowers = new List<Integrations.IntegrationReconciler.Borrower>();
        if (Picked(chosen, "integrations", out var integrationItems))
            if ((failed = await ApplyIntegrationsAsync(app, integrationItems, n, groupIds, touched, borrowers, ct)) is not null) return Stop(failed);

        // 退役欄位的檢查不在這裡：主檔、應用程式、整合調和全部做完才判一次（審查 N6，見 ApplyAsync 結尾）

        // 10. 版號、基準（§9.2）、稽核（§9.3）
        return await FinishAsync(app, n, ctx, mine, candidate, masters, selected, chosen, groupIds, grants, touched, masterApplied, skippedOnly, masterSkipped, warnings, ct)
            with { Borrowers = borrowers, MasterNotApplied = shares.Rows };
    }

    // ---- ApplyOneAsync 的各步驟（依套用順序）----

    private static bool IsNew(AppUpgradePreviewer.CompareContext ctx, UpgradeItemResponse i) => !ctx.C.ContainsKey(i.Id);

    private static bool Picked(List<UpgradeItemResponse> chosen, string section, out List<UpgradeItemResponse> list) =>
        (list = chosen.Where(i => i.Section == section).ToList()).Count > 0;

    private async Task<(ServiceResult? Failure, Dictionary<string, long> GroupIds)> CreateUsedGroupsAsync(
        AppUpgradePreviewer.CompareContext ctx, AppUpgradePreviewer.Comparison mine, HashSet<string> selected, LocaleContext lc, CancellationToken ct)
    {
        var n = ctx.New;
        var usedGroups = UsedGroups(ctx, mine, selected);
        var groupIds = new Dictionary<string, long>(StringComparer.Ordinal);
        var created = new Dictionary<long, long>();
        foreach (var (code, id) in ctx.PackageGroups)
        {
            if (id is not { } value) continue;
            if (value > 0) { groupIds[code] = value; continue; }
            if (!usedGroups.Contains(value)) continue;
            var name = n.Groups.First(g => g.Code == code).Name.Resolve(lc);
            var r = await sender.Send(new CreateGroupRequest(name, lc.Locale), ct);
            if (!r.IsSuccess) return (r, groupIds);
            groupIds[code] = created[value] = ((AdminGroupResponse)r.Data!).Id;
        }
        return (null, groupIds);
    }

    private async Task<(ServiceResult? Failure, List<App> Masters)> RequiredMastersAsync(AppPackageData n, CancellationToken ct)
    {
        var masters = new List<App>();
        foreach (var r in n.Manifest.Requires.Masters)
            if (await apps.GetByKeyAsync(r.Id, ct) is { } master)
            {
                // 預檢已擋；交易內再守一次，不建立指向非主檔（例如範本）的使用關係（codex 審查必修 2）。
                // 回只帶訊息的 upgradeStale：畫面重新預覽，由預覽列出擋下原因（upgradeBlocked 會被當成附完整預覽，codex 第二輪）
                if (master.Kind != AppKind.Master) return (ServiceResult.Conflict(AppMessages.UpgradeStale, AppMessages.UpgradeStaleCode), masters);
                masters.Add(master);
            }
        return (null, masters);
    }

    private async Task<(ServiceResult? Failure, Dictionary<string, long> NewBlocks)> AddNewBlocksAsync(
        App app, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, List<UpgradeItemResponse> chosen, State state, CancellationToken ct)
    {
        var newBlocks = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var item in chosen.Where(i => i.Section == "blocks" && IsNew(ctx, i)))
        {
            var (moduleCode, blockCode) = Split(item.Id["block:".Length..]);
            var block = n.Modules.First(m => m.Code == moduleCode).Blocks.First(b => b.Code == blockCode);
            var added = await sender.Send(new AddBlockRequest(state.Modules[moduleCode].Key, block.Label), ct);
            if (!added.IsSuccess) return (added, newBlocks);
            var response = (BlockResponse)added.Data!;
            if (block.Collapsed || block.Columns is not null)
            {
                var updated = await sender.Send(new UpdateBlockRequest(response.Id, block.Label, block.Collapsed, block.Columns ?? response.Columns), ct);
                if (!updated.IsSuccess) return (updated, newBlocks);
            }
            newBlocks[$"{moduleCode}.{blockCode}"] = response.Id;
            apps.AddBindings([], [], [new AppBlock { AppId = app.Id, Name = $"{moduleCode}.{blockCode}", BlockId = response.Id }]);
        }
        return (null, newBlocks);
    }

    private async Task<(List<ContributionInput> Contributions, List<(string Module, string Block, TemplateField Field)> AddedFields)> CollectNewFieldsAsync(
        AppPackageData n, AppUpgradePreviewer.CompareContext ctx, State state, HashSet<string> selected, Dictionary<string, long> newBlocks,
        List<string> warnings, LocaleContext lc, CancellationToken ct)
    {
        var excluded = ctx.Baseline is null ? new HashSet<string>()
            : (JsonSerializer.Deserialize<List<string>>(ctx.Baseline.ExcludedFieldsJson) ?? []).ToHashSet(StringComparer.Ordinal);
        var contributions = new List<ContributionInput>();
        var addedFields = new List<(string Module, string Block, TemplateField Field)>();
        foreach (var m in n.Modules.Where(m => state.Modules.ContainsKey(m.Code)))
            foreach (var b in m.Blocks)
            {
                var blockName = $"{m.Code}.{b.Code}";
                // 新區塊帶出它底下現況沒有的欄位；開啟時排除的另列在預覽上，有勾才建（審查 S3、複核 N1）
                var fresh = newBlocks.ContainsKey(blockName)
                    ? b.Fields.Where(f => !state.Fields.ContainsKey($"{m.Code}.{f.Code}")
                        && (!excluded.Contains($"{m.Code}.{f.Code}") || selected.Contains($"field:{m.Code}.{f.Code}"))).ToList()
                    : b.Fields.Where(f => selected.Contains($"field:{m.Code}.{f.Code}") && !ctx.C.ContainsKey($"field:{m.Code}.{f.Code}")).ToList();
                if (fresh.Count == 0) continue;
                // 新版的區塊在現況可能不在（客戶刪了或換了），欄位就放進模組的第一個區塊
                var blockId = newBlocks.TryGetValue(blockName, out var nb) ? nb
                    : state.Blocks.TryGetValue(blockName, out var eb) ? eb : state.FirstBlock[m.Code];
                var hasRecords = await records.AnyByModuleAsync(state.Modules[m.Code].Id, ct);
                contributions.Add(new ContributionInput(m.Code, state.Modules[m.Code].Key, b.Code, b.Label,
                    fresh.Select(f => hasRecords ? NotRequired(f, warnings, lc) : f).ToList(), blockId, None, None));
                addedFields.AddRange(fresh.Select(f => (m.Code, b.Code, f)));
            }
        return (contributions, addedFields);
    }

    private async Task<List<(AppContribution Decl, ContributionInput Input, bool Fresh)>> CollectContributionsAsync(
        AppPackageData n, AppUpgradePreviewer.CompareContext ctx, State state, InstantiationSeeds masterSeeds, HashSet<string> selected,
        List<ContributionInput> contributions, List<(string Module, string Block, TemplateField Field)> addedFields,
        List<string> warnings, LocaleContext lc, CancellationToken ct)
    {
        var contributed = new List<(AppContribution Decl, ContributionInput Input, bool Fresh)>();
        foreach (var c in n.Contributions)
        {
            var symbol = $"{c.Master}/{c.Module}";
            if (!masterSeeds.Modules.TryGetValue(symbol, out var host)) continue;
            var fresh = !ctx.C.ContainsKey($"contribution:{symbol}");
            if (fresh && !selected.Contains($"contribution:{symbol}")) continue;
            var fields = c.Fields.Where(f => !state.Fields.ContainsKey($"{symbol}.{f.Code}")
                && (fresh || selected.Contains($"field:{symbol}.{f.Code}"))).ToList();
            if (!fresh && fields.Count == 0) continue;
            long? blockId = state.Blocks.TryGetValue($"{symbol}.{c.Block.Code}", out var existingBlock) ? existingBlock
                : ctx.Current.Contributions.FirstOrDefault(x => $"{x.Master}/{x.Module}" == symbol) is { } cur
                    && state.Blocks.TryGetValue($"{symbol}.{cur.Block.Code}", out var renamed) ? renamed : null;
            var hasRecords = fields.Count > 0 && await records.AnyByModuleAsync(host.Id, ct);
            var input = new ContributionInput(symbol, host.Key, c.Block.Code, c.Block.Name,
                fields.Select(f => hasRecords ? NotRequired(f, warnings, lc) : f).ToList(), blockId, None, None);
            contributions.Add(input);
            contributed.Add((c, input, fresh));
            if (blockId is not null) addedFields.AddRange(fields.Select(f => (symbol, c.Block.Code, f)));
        }
        return contributed;
    }

    private async Task<ServiceResult?> InstantiateNewAsync(
        App app, AppPackageData n, State state, InstantiationSeeds masterSeeds, HashSet<string> newModules, Dictionary<string, long> newBlocks,
        List<ContributionInput> contributions, IReadOnlyDictionary<string, string> moduleKeys, Dictionary<string, long> groupIds,
        Dictionary<string, string> external, List<string> warnings, List<JsonObject> grants, CancellationToken ct)
    {
        var sub = n with
        {
            Modules = n.Modules.Where(m => newModules.Contains(m.Code)).ToList(),
            Reports = [], Workflows = [], Conversions = [], Events = [], PrintTemplates = [], Checks = [], Ledgers = [],
            Integrations = [], Contributions = [], TaskRules = [], ApprovalFlows = []
        };
        var overrides = sub.Modules.ToDictionary(m => m.Code,
            m => new InstantiateModuleInput(m.Code, moduleKeys.GetValueOrDefault(m.Code) ?? m.Key, null));
        var instantiated = await instantiator.InstantiateAsync(AppPackageAdapter.ToTemplate(sub), overrides, new HashSet<string>(), ct,
            new AppInstantiation(groupIds, external, n.FieldAccess, n.OptionScopes, Seeds(state, masterSeeds), contributions,
                TemplateInstantiator.DetailParentsOf(AppPackageAdapter.ToTemplate(n))) { DeferSubjects = true });
        if (!instantiated.IsSuccess) return instantiated;
        var result = (InstantiateTemplateResponse)instantiated.Data!;
        warnings.AddRange(result.Warnings);
        foreach (var code in Commands.AppOpener.ActivationOrder(sub))
        {
            var activated = await sender.Send(new ActivateModuleRequest(result.Modules.First(m => m.Code == code).Key), ct);
            if (!activated.IsSuccess) return activated;
        }
        foreach (var m in result.Modules) app.Modules.Add(new AppModule { AppId = app.Id, Code = m.Code, ModuleId = m.Id });
        // 主檔的新模組：權限寫成主檔名下的來源記錄，最後重算（§9.6.3，同開啟的 RecordGrantsAsync）
        if (app.Kind == AppKind.Master)
            foreach (var m in sub.Modules)
                await masterGrants.GrantAsync(GrantSource.Master, app.Id, result.Modules.First(x => x.Code == m.Code).Id,
                    m.Permissions.Where(p => groupIds.ContainsKey(p.Group)).Select(p => (groupIds[p.Group], p.Privileges, p.Scope ?? DataScope.All)), ct);
        // 新模組附帶的權限也進稽核明細（審查 S2）
        foreach (var m in sub.Modules)
        {
            foreach (var p in m.Permissions.Where(p => groupIds.ContainsKey(p.Group)))
                grants.Add(Grant($"permission:{m.Code}:{groupIds[p.Group]}", "privileges",
                    JsonSerializer.SerializeToNode(new { p.Privileges, p.Scope }, TemplateJson.Options)));
            foreach (var a in n.FieldAccess.Where(a => Split(a.Field).Module == m.Code && groupIds.ContainsKey(a.Group)))
                grants.Add(Grant($"fieldAccess:{a.Field}:{groupIds[a.Group]}", "access", JsonValue.Create(a.Access.ToString())));
            foreach (var o in n.OptionScopes.Where(o => Split(o.Option).Module == m.Code && o.Groups.Any(groupIds.ContainsKey)))
                grants.Add(Grant($"optionScope:{o.Option}", "groups", ToNode(o.Groups.Where(groupIds.ContainsKey).Select(g => groupIds[g]).Distinct().Order())));
        }
        var ids = result.Ids!;
        apps.AddBindings(
            ids.FieldIds.Where(x => !state.Fields.ContainsKey(x.Key) && !masterSeeds.Fields.ContainsKey(x.Key))
                .Select(x => new AppField { AppId = app.Id, Name = x.Key, FieldId = x.Value }),
            ids.OptionIds.Where(x => !state.Options.ContainsKey(x.Key) && !masterSeeds.Options.ContainsKey(x.Key))
                .Select(x => new AppOption { AppId = app.Id, Name = x.Key, OptionId = x.Value }),
            ids.BlockIds.Where(x => !state.Blocks.ContainsKey(x.Key) && !newBlocks.ContainsKey(x.Key))
                .Select(x => new AppBlock { AppId = app.Id, Name = x.Key, BlockId = x.Value }));
        return null;
    }

    private async Task<ServiceResult?> AddNewOptionsAsync(
        App app, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, List<UpgradeItemResponse> chosen, State state, CancellationToken ct)
    {
        foreach (var item in chosen.Where(i => i.Section == "options" && IsNew(ctx, i)))
        {
            var name = item.Id["option:".Length..];
            var parent = ctx.N[item.Id].Parent!["field:".Length..];
            var option = FieldsOf(n, item.Module!).SelectMany(f => f.Options).First(o => $"{item.Module}.{o.Code}" == name);
            var added = await sender.Send(new AddOptionRequest(state.Fields[parent], option.Label, option.Color), ct);
            if (!added.IsSuccess) return added;
            apps.AddBindings([], [new AppOption { AppId = app.Id, Name = name, OptionId = ((OptionResponse)added.Data!).Id }], []);
        }
        return null;
    }

    private async Task<ServiceResult?> ApplyChangedItemAsync(
        App app, UpgradeItemResponse item, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, State state, TemplateInstantiator.IdMap map,
        CancellationToken ct)
    {
        var props = Applied(item);
        switch (item.Section)
        {
            case "app":
                app.NameI18n = MergeText(app.NameI18n, n.Manifest.Name, props, "name");
                if (props.Contains("icon")) app.Icon = n.Manifest.Icon;
                return null;
            case "modules": return await UpdateModuleItemAsync(item, props, n, ctx, state, map, ct);
            case "blocks": return await UpdateBlockItemAsync(item, props, n, ctx, state, ct);
            case "contributions": return await UpdateContributionItemAsync(item, props, n, ctx, state, ct);
            case "fields": return await UpdateFieldItemAsync(item, props, n, ctx, state, map, ct);
            case "options": return await UpdateOptionItemAsync(item, props, n, ctx, state, ct);
            default: return null;
        }
    }

    private async Task<ServiceResult?> UpdateModuleItemAsync(
        UpgradeItemResponse item, HashSet<string> props, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, State state, TemplateInstantiator.IdMap map,
        CancellationToken ct)
    {
        var merged = Merge(ctx.Current.Modules.First(m => m.Code == item.Module), n.Modules.First(m => m.Code == item.Module), props);
        var titleTemplate = merged.TitleTemplate is null ? null : Domain.Modules.TitleTemplate.Map(merged.TitleTemplate,
            code => map.Fields.TryGetValue(TemplateGraph.Qualify(merged.Code, code), out var id) ? id.ToString(CultureInfo.InvariantCulture) : null);
        long? titleField = merged.TitleField is { } tf && map.Fields.TryGetValue(TemplateGraph.Qualify(merged.Code, tf), out var tid) ? tid : null;
        // 找不到標題欄位或樣板裡的欄位：回 400，不送 null 清掉客戶現有的標題設定（審查 M2）
        if (merged.TitleField is not null && titleField is null)
            return ServiceResult.Invalid(new Dictionary<string, string[]> { [$"{item.Id}.titleField"] = [AppMessages.UpgradeTitleFieldMissing(merged.TitleField)] });
        if (merged.TitleTemplate is not null && titleTemplate is null)
        {
            // 訊息只帶對不上的那個代號（複核 S-b）；樣板解析不了才帶整串
            var absent = Domain.Modules.TitleTemplate.Tokens(merged.TitleTemplate)
                .FirstOrDefault(code => !map.Fields.ContainsKey(TemplateGraph.Qualify(merged.Code, code))) ?? merged.TitleTemplate;
            return ServiceResult.Invalid(new Dictionary<string, string[]> { [$"{item.Id}.titleTemplate"] = [AppMessages.UpgradeTitleFieldMissing(absent)] });
        }
        // 資料範圍依據（subject）不在這裡送：5b 統一套（ApplySubjectsAsync）
        if (Fail(await sender.Send(new UpdateModuleRequest(state.Modules[merged.Code].Key, merged.Name, merged.Icon, merged.Section,
                titleField, titleTemplate, merged.TasksEnabled), ct), item.Id) is { } failed) return failed;
        // 複製記錄（s4p2 K-04）：只能由套件宣告，採用了 copy 就照新版整份取代（重設欄位找不到回 400，不默默少重設）
        if (props.Contains("copy") && await modules.GetByKeyAsync(state.Modules[merged.Code].Key, includeChildren: false, ct) is { } target)
        {
            var reset = new List<long>();
            foreach (var code in merged.Copy?.Reset ?? [])
            {
                if (!map.Fields.TryGetValue(TemplateGraph.Qualify(merged.Code, code), out var id))
                    return ServiceResult.Invalid(new Dictionary<string, string[]> { [$"{item.Id}.copy"] = [AppMessages.UpgradeTitleFieldMissing(code)] });
                reset.Add(id);
            }
            target.Copy = merged.Copy is { } copy ? new ModuleCopy(copy.Enabled, reset) : null;
            await uow.CommitAsync(ct);
        }
        return null;
    }

    /// <summary>
    /// 5b. 資料範圍依據（格式 31）：新模組帶的、既有模組採用了 subject 的，走設計器同一個指令（權限設定才能改、記稽核、ModuleSubjectRules 驗證）。
    /// 順序依新、舊主體依賴決定（hr1b 審查 r2 必修 1）：每一輪挑「現在送得過」的那個——經參照的要等目標的主體人員已是使用者欄位，
    /// 主體人員不再是使用者欄位的（清掉、只剩部門、改經參照）要等別的模組都不再經參照依賴它；同樣就緒時照
    /// 使用者欄位／只有部門 → 經參照 → 清掉的順序。都不就緒（最終定義本身不合法）就照順序送第一個，讓守衛回 400、外層交易整個回滾。
    /// 欄位找不到回 400，不送 null 清掉客戶現有的設定。
    /// </summary>
    private async Task<ServiceResult?> ApplySubjectsAsync(
        List<UpgradeItemResponse> chosen, HashSet<string> newModules, AppPackageData n, AppUpgradePreviewer.CompareContext ctx,
        TemplateInstantiator.IdMap map, State state, CancellationToken ct)
    {
        var templates = new List<(string ItemId, TemplateModule Module)>();
        foreach (var m in n.Modules.Where(m => newModules.Contains(m.Code) && m.Subject is not null)) templates.Add(($"module:{m.Code}", m));
        foreach (var item in chosen.Where(i => i.Section == "modules" && !IsNew(ctx, i) && Applied(i).Contains("subject")))
            templates.Add((item.Id, Merge(ctx.Current.Modules.First(m => m.Code == item.Module), n.Modules.First(m => m.Code == item.Module), Applied(item))));
        if (templates.Count == 0) return null;

        var pending = new List<(string ItemId, string Key, long? Person, long? Department)>();
        foreach (var (itemId, m) in templates)
        {
            long? SubjectField(string? code, string key, out ServiceResult? error)
            {
                error = null;
                if (code is null) return null;
                if (map.Fields.TryGetValue(TemplateGraph.Qualify(m.Code, code), out var id)) return id;
                error = ServiceResult.Invalid(new Dictionary<string, string[]> { [$"{itemId}.subject.{key}"] = [AppMessages.UpgradeSubjectFieldMissing(code)] });
                return null;
            }
            var person = SubjectField(m.Subject?.Person, "person", out var personError);
            if (personError is not null) return personError;
            var department = SubjectField(m.Subject?.Department, "department", out var departmentError);
            if (departmentError is not null) return departmentError;
            pending.Add((itemId, state.Modules[m.Code].Key, person, department));
        }

        // 模擬每個模組目前的主體人員：是不是使用者欄位、經參照指到哪個模組
        var all = await modules.ListWithFieldsAsync(ct);
        var fields = all.SelectMany(ModuleService.ModuleSubjectRules.FieldsOf).ToDictionary(f => f.Id);
        (bool User, string? Via) Kind(long? person) => person is { } id && fields.TryGetValue(id, out var f)
            ? (f.Type == FieldType.User, f.Type == FieldType.Reference && f.Config.RefTarget is { Kind: ReferenceTarget.ModuleKind } t ? t.Key : null)
            : (false, null);
        var now = all.ToDictionary(m => m.Key, m => Kind(m.SubjectPersonFieldId));
        int Rank((string, string, long? Person, long? Department) p) =>
            Kind(p.Person) is { Via: not null } ? 1 : p.Person is null && p.Department is null ? 2 : 0;
        bool Ready((string, string Key, long? Person, long?) p)
        {
            var kind = Kind(p.Person);
            if (kind.Via is { } target && !(now.TryGetValue(target, out var t) && t.User)) return false;
            return kind.User || !now.Any(o => o.Key != p.Key && o.Value.Via == p.Key);
        }

        var rest = pending.OrderBy(Rank).ToList();
        while (rest.Count > 0)
        {
            var next = rest.FirstOrDefault(Ready);
            if (next.ItemId is null) next = rest[0];
            rest.Remove(next);
            if (Fail(await sender.Send(new ModuleService.Commands.SetModuleSubject.SetModuleSubjectRequest(
                    next.Key, next.Person, next.Department), ct), next.ItemId) is { } failed) return failed;
            now[next.Key] = Kind(next.Person);
        }
        return null;
    }

    private async Task<ServiceResult?> UpdateBlockItemAsync(
        UpgradeItemResponse item, HashSet<string> props, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, State state,
        CancellationToken ct)
    {
        var name = item.Id["block:".Length..];
        var (cm, cb) = Split(name);
        var merged = Merge(BlockOf(ctx.Current, cm, cb), BlockOf(n, cm, cb), props);
        var blockId = state.Blocks[name];
        return Fail(await sender.Send(new UpdateBlockRequest(blockId, merged.Label, merged.Collapsed,
                merged.Columns ?? state.BlockColumns[blockId]), ct), item.Id);
    }

    private async Task<ServiceResult?> UpdateContributionItemAsync(
        UpgradeItemResponse item, HashSet<string> props, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, State state,
        CancellationToken ct)
    {
        // 貢獻本身只比區塊（名稱）；權限的修改只列出（Q12）
        var symbol = item.Module!;
        var incoming = ContributionOf(n, symbol)!;
        var current = ContributionOf(ctx.Current, symbol);
        if (!props.Contains("block") || current is null || !state.Blocks.TryGetValue($"{symbol}.{current.Block.Code}", out var blockId)) return null;
        var block = state.Loaded[symbol].Blocks.First(b => b.Id == blockId);
        return Fail(await sender.Send(new UpdateBlockRequest(blockId, incoming.Block.Name, block.Collapsed, block.Columns), ct), item.Id);
    }

    private async Task<ServiceResult?> UpdateFieldItemAsync(
        UpgradeItemResponse item, HashSet<string> props, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, State state, TemplateInstantiator.IdMap map,
        CancellationToken ct)
    {
        ServiceResult? failed;
        var name = item.Id["field:".Length..];
        var (fm, _) = Split(name);
        var current = FieldOf(ctx.Current, name);
        var merged = MergeField(current, FieldOf(n, name)!, props);
        var fieldId = state.Fields[name];
        if (props.Any(p => p != "active"))
            if ((failed = Fail(await sender.Send(new UpdateFieldRequest(fieldId, merged.Type, merged.Label,
                    map.Config(fm, merged, withDefaults: true), state.FieldBlock[fieldId], SkipLookupCycleCheck: true, PackageFormulaUpgrade: true), ct), item.Id)) is not null) return failed;
        if (props.Contains("active"))
        {
            if ((failed = Fail(await sender.Send(new SetFieldStatusRequest(fieldId,
                    merged.Active == false ? FieldStatus.Inactive : FieldStatus.Active), ct), item.Id)) is not null) return failed;
            if (merged.Active == false) retired.Retired(fieldId);
        }
        return null;
    }

    /// <summary>
    /// 套用前：這次要改欄位的各模組（含貢獻目標的主檔），查表相依環內的有向邊（module id → 邊）。
    /// 先依 module id 收集去重，每個模組只算一次；找不到欄位所屬模組就拒絕，不靜默略過。
    /// </summary>
    private static (ServiceResult? Failure, Dictionary<long, HashSet<(long From, long To)>> Before) SnapshotLookupCycles(
        List<UpgradeItemResponse> chosen, AppUpgradePreviewer.CompareContext ctx, State state)
    {
        var owners = new Dictionary<long, Module>();
        foreach (var item in chosen.Where(i => i.Section == "fields" && !IsNew(ctx, i)))
        {
            if (!state.Fields.TryGetValue(item.Id["field:".Length..], out var fieldId)
                || state.Loaded.Values.FirstOrDefault(m => m.Blocks.Any(b => b.Fields.Any(f => f.Id == fieldId))) is not { } module)
                return (ServiceResult.Invalid(new Dictionary<string, string[]> { [item.Id] = [AppMessages.UpgradeItemNotApplicable] }), []);
            owners.TryAdd(module.Id, module);
        }
        return (null, owners.ToDictionary(o => o.Key, o => FieldRules.LookupCycleEdges(o.Value)));
    }

    /// <summary>套用後：同一批模組的查表相依環內不能比套用前多出邊（本次新增、擴大或重接的循環），舊循環放行。</summary>
    private async Task<ServiceResult?> CheckLookupCyclesAsync(Dictionary<long, HashSet<(long From, long To)>> before, LocaleContext lc, CancellationToken ct)
    {
        foreach (var (moduleId, members) in before)
        {
            if (await modules.GetByIdAsync(moduleId, includeChildren: true, ct) is not { } module)
                return ServiceResult.NotFound(AppMessages.UpgradeItemNotApplicable);
            if (FieldRules.CheckLookupCycleGrowth(module, members, lc) is { } cycle) return cycle;
        }
        return null;
    }

    private async Task<ServiceResult?> UpdateOptionItemAsync(
        UpgradeItemResponse item, HashSet<string> props, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, State state,
        CancellationToken ct)
    {
        var name = item.Id["option:".Length..];
        var (om, oc) = Split(name);
        var merged = Merge(OptionOf(ctx.Current, om, oc)!, OptionOf(n, om, oc)!, props);
        var optionId = state.Options[name];
        return Fail(await sender.Send(new UpdateOptionRequest(optionId, merged.Label, merged.Color, state.OptionActive[optionId]), ct),
                item.Id);
    }

    private async Task<ServiceResult?> SaveRulesAndViewsAsync(
        List<UpgradeItemResponse> chosen, HashSet<string> newModules, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, State state,
        TemplateInstantiator.IdMap map, CancellationToken ct)
    {
        ServiceResult? failed;
        if (Picked(chosen, "rules", out var rules))
            foreach (var item in rules.Where(i => !newModules.Contains(i.Module!)))
            {
                var m = n.Modules.First(x => x.Code == item.Module);
                if ((failed = Fail(await sender.Send(new SaveRulesRequest(state.Modules[m.Code].Key, m.Rules.Select(r => map.Rule(m.Code, r)).ToList()), ct),
                        item.Id)) is not null) return failed;
            }
        if (Picked(chosen, "views", out var viewItems))
            foreach (var item in viewItems.Where(i => !newModules.Contains(i.Module!)))
                if ((failed = await SaveViewAsync(item, n, ctx, state, map, ct)) is not null) return failed;
        return null;
    }

    private async Task<ServiceResult?> ApplyFlowsAndReportsAsync(
        App app, List<UpgradeItemResponse> chosen, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, State state, TemplateInstantiator.IdMap map,
        InstantiationSeeds masterSeeds, Dictionary<string, long> groupIds, HashSet<string> newModules, LocaleContext lc, List<string> warnings,
        CancellationToken ct)
    {
        ServiceResult? failed;
        var idMap = new TemplateIdMap(map.Fields, map.FieldKeys, map.Options, map.Blocks, map.Modules.ToDictionary(x => x.Key, x => x.Value.Key));
        if ((failed = await flowUpgrader.ApplyAsync(chosen, ctx, idMap, groupIds, newModules, lc, warnings, ct)) is not null) return failed;

        // 報表
        if (Picked(chosen, "reports", out var reportItems))
            if ((failed = await SaveReportsAsync(app, reportItems, n, ctx, state, masterSeeds, groupIds, warnings, ct)) is not null) return failed;
        if ((failed = await flowUpgrader.ApplyTaskRulesAsync(chosen, ctx, idMap, app.Id, warnings, ct)) is not null) return failed;
        return null;
    }

    private async Task<Outcome> FinishAsync(
        App app, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, AppUpgradePreviewer.Comparison mine, SourcedPackage candidate,
        List<App> masters, HashSet<string> selected, List<UpgradeItemResponse> chosen, Dictionary<string, long> groupIds, List<JsonObject> grants,
        List<(string AppKey, string Code)> touched, int masterApplied, bool skippedOnly, int masterSkipped, List<string> warnings, CancellationToken ct)
    {
        var from = app.PackageVersion;
        var skippedCount = mine.Items.Count(i => i.Applicable && !selected.Contains(i.Id));
        app.TouchRowVersion();
        if (skippedOnly)
        {
            // T56：主檔沒有新版，版號與基準原文不變，只從略過紀錄拿掉這次勾回的（A71）
            var baseline = ctx.Baseline!;
            baseline.SkippedJson = JsonSerializer.Serialize((JsonSerializer.Deserialize<List<SkippedItem>>(baseline.SkippedJson) ?? [])
                .Where(x => !selected.Contains(x.Id)).ToList());
            apps.UpdateBaseline(baseline);
            WriteMasterAudit(app, from, chosen, skippedCount, grants);
            await uow.CommitAsync(ct);
            return new Outcome(null, chosen.Count, touched, skippedCount);
        }
        app.PackageVersion = n.Manifest.Version;
        app.FormatVersion = n.FormatVersion;
        // 外部資料來源（tx1a §8.8）沒有逐項比對：升版整份換成新版的宣告，執行狀態（依來源代號）保留
        app.FeedsJson = DataFeedService.FeedDeclarations.ToJson(n.Feeds);
        // 結構（s4p2 K-02）：整份依新版宣告同步（同 feeds；UpgradeItems 不逐項比）
        app.StructuresJson = StructureService.StructureDeclarations.ToJson(n.Structures);
        app.Requires = AppOpenPlanner.RequiresOf(n);
        // 新版第一次用到的主檔（新貢獻、新的主檔符號）補記使用關係，同開啟（審查 M1）：主檔的開關、匯出、刪除與更新提示都靠它
        var used = (await shared.ListUsesAsync(ct)).Where(u => u.AppId == app.Id).Select(u => u.MasterAppId).ToHashSet();
        foreach (var master in masters.Where(m => used.Add(m.Id)))
            shared.AddUse(new AppMasterUse { AppId = app.Id, MasterAppId = master.Id });
        WriteBaseline(app, candidate, ctx, mine, selected, groupIds);
        if (app.Kind == AppKind.Master)
        {
            WriteMasterAudit(app, from, chosen, skippedCount, grants);
            await RewriteMergedCopyAsync(app, candidate, ct);
        }
        else WriteAudit(app, from, chosen, skippedCount + masterSkipped, grants, masterApplied);
        await uow.CommitAsync(ct);
        // 期間鎖定組（格式 25）：只建勾選的新鎖定組（連同成員與授權）、勾選的新成員；既有鎖定組的授權只列出不補（Q5），
        // 鎖定日、歷程與客戶的改動不動（s3b 設計 §4.8、s3b1 審查必修 2）
        await periodLocks.InstallAsync(app, n.PeriodLocks, groupIds, ct, selected);
        // 同積木包的履約來源（格式 32，s3c K-04）：整份依新版宣告同步（是平台推導的設定，不是客戶資料）；沒勾選加入的欄位那條略過
        await integrations.SyncPackageTraceTotalsAsync(app, n.TraceTotals, ct);
        // 計畫（s4p4）：整份依新版宣告同步；範圍改了就關閉排程，結果頁當場寫出來（U-35）
        warnings.AddRange(await plans.SyncAsync(app, n, ct));
        return new Outcome(null, chosen.Count, touched, skippedCount);
    }

    // ---- 現況 ----

    private sealed record State(
        Dictionary<string, (long Id, string Key)> Modules, Dictionary<string, long> Fields, Dictionary<string, string> FieldKeys,
        Dictionary<string, long> Options, Dictionary<string, long> Blocks, Dictionary<long, long> FieldBlock, Dictionary<long, int> BlockColumns,
        Dictionary<long, bool> OptionActive, Dictionary<string, long> FirstBlock, Dictionary<string, Module> Loaded)
    {
        /// <summary><see cref="Fields"/> 裡的下拉欄位（條件值要不要換選項代號看它）。</summary>
        public HashSet<string> OptionFields { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>應用程式的模組、欄位、選項、區塊，代號照比對模式匯出（有對照列的用開啟時的代號，其他 f_／b_／o_ 加 id）。</summary>
    private async Task<State> LoadStateAsync(App app, InstantiationSeeds masterSeeds, CancellationToken ct)
    {
        var members = new List<Module>();
        foreach (var member in app.Modules)
            if (await modules.GetByIdAsync(member.ModuleId, includeChildren: true, ct) is { } m) members.Add(m);
        var codeOf = app.Modules.ToDictionary(m => m.ModuleId, m => m.Code);
        var bindings = await apps.GetBindingsAsync(app.Id, ct);
        var codes = AppExporter.ExportCodeBook(members, codeOf, bindings, []);
        var s = new State([], [], [], [], [], [], [], [], [], []);
        foreach (var m in members)
        {
            var code = codeOf[m.Id];
            s.Modules[code] = (m.Id, m.Key);
            s.Loaded[code] = m;
            if (m.Blocks.OrderBy(b => b.Sequence).FirstOrDefault() is { } first) s.FirstBlock[code] = first.Id;
            foreach (var b in m.Blocks)
            {
                s.Blocks[$"{code}.{codes.Block(b.Id)}"] = b.Id;
                s.BlockColumns[b.Id] = b.Columns;
                foreach (var f in b.Fields)
                {
                    s.Fields[$"{code}.{codes.Field(f)}"] = f.Id;
                    s.FieldKeys[$"{code}.{codes.Field(f)}"] = f.Key;
                    s.FieldBlock[f.Id] = b.Id;
                    if (f.Type is FieldType.Enum or FieldType.MultiEnum) s.OptionFields.Add($"{code}.{codes.Field(f)}");
                    foreach (var o in f.Options)
                    {
                        s.Options[$"{code}.{codes.Option(o.Id)}"] = o.Id;
                        s.OptionActive[o.Id] = o.Active;
                    }
                }
            }
        }
        // 貢獻（§9.6.2 貢獻）：主檔模組上屬於本應用程式的區塊、欄位、選項，對照列名稱是主檔符號（partner/partner.industry）
        foreach (var (symbol, (moduleId, _)) in masterSeeds.Modules)
        {
            var prefix = symbol + ".";
            if (await modules.GetByIdAsync(moduleId, includeChildren: true, ct) is not { } host) continue;
            s.Loaded[symbol] = host;
            var blocks = host.Blocks.ToDictionary(b => b.Id);
            var fields = host.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
            foreach (var (name, id) in bindings.Blocks.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal) && blocks.ContainsKey(x.Value)))
            {
                s.Blocks[name] = id;
                s.BlockColumns[id] = blocks[id].Columns;
            }
            foreach (var (name, id) in bindings.Fields.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal) && fields.ContainsKey(x.Value)))
            {
                s.Fields[name] = id;
                s.FieldKeys[name] = fields[id].Key;
                if (fields[id].Type is FieldType.Enum or FieldType.MultiEnum) s.OptionFields.Add(name);
                s.FieldBlock[id] = fields[id].BlockId;
                foreach (var o in fields[id].Options) s.OptionActive[o.Id] = o.Active;
            }
            foreach (var (name, id) in bindings.Options.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal) && s.OptionActive.ContainsKey(x.Value)))
                s.Options[name] = id;
        }
        return s;
    }

    private static InstantiationSeeds Seeds(State s, InstantiationSeeds masters)
    {
        var fields = new Dictionary<string, long>(masters.Fields);
        var keys = new Dictionary<string, string>(masters.FieldKeys);
        var options = new Dictionary<string, long>(masters.Options);
        var mods = new Dictionary<string, (long Id, string Key)>(masters.Modules);
        foreach (var (k, v) in s.Fields) fields[k] = v;
        foreach (var (k, v) in s.FieldKeys) keys[k] = v;
        foreach (var (k, v) in s.Options) options[k] = v;
        foreach (var (k, v) in s.Modules) mods[k] = v;
        return new InstantiationSeeds(fields, keys, options, mods, new HashSet<string>(masters.OptionFields.Concat(s.OptionFields), StringComparer.Ordinal));
    }

    private static (string Module, string Code) Split(string qualified)
    {
        var dot = qualified.LastIndexOf('.');
        return (qualified[..dot], qualified[(dot + 1)..]);
    }

    private static TemplateBlock BlockOf(AppPackageData p, string module, string code) =>
        ContributionOf(p, module) is { } c ? new TemplateBlock(c.Block.Code, c.Block.Name, false, c.Fields)
            : p.Modules.First(m => m.Code == module).Blocks.First(b => b.Code == code);

    /// <summary>模組代號是主檔符號（partner/partner）時找本應用程式對它的貢獻。</summary>
    private static AppContribution? ContributionOf(AppPackageData p, string module) =>
        module.Contains('/') ? p.Contributions.FirstOrDefault(c => $"{c.Master}/{c.Module}" == module) : null;

    /// <summary>模組（或貢獻）上的全部欄位。</summary>
    private static IEnumerable<TemplateField> FieldsOf(AppPackageData p, string module) =>
        ContributionOf(p, module)?.Fields ?? p.Modules.FirstOrDefault(m => m.Code == module)?.Blocks.SelectMany(b => b.Fields) ?? [];

    private static TemplateField? FieldOf(AppPackageData p, string qualified)
    {
        var (module, code) = Split(qualified);
        return FieldsOf(p, module).FirstOrDefault(f => f.Code == code);
    }

    private static TemplateOption? OptionOf(AppPackageData p, string module, string code) =>
        FieldsOf(p, module).SelectMany(f => f.Options).FirstOrDefault(o => o.Code == code);

    /// <summary>
    /// 這次勾選的項目會用到的群組（#95 S9）：新物件整個算，連同隨它一起建、不另列的子項目；
    /// 既有物件只算會寫入的屬性（簽核流程換節點或連線時整張圖重寫，節點裡的群組也算）。
    /// </summary>
    private static HashSet<long> UsedGroups(
        AppUpgradePreviewer.CompareContext ctx, AppUpgradePreviewer.Comparison mine, IReadOnlySet<string> selected)
    {
        var listed = mine.Items.ToDictionary(i => i.Id);
        var used = new HashSet<long>();
        void Collect(UpgradeItem item, IReadOnlySet<string>? only)
        {
            if (only is null && item.GroupId is { } group) used.Add(group);
            foreach (var (name, value) in item.Props)
                if (only is null || only.Contains(name)) used.UnionWith(UpgradeItems.GroupRefs(name, value));
        }
        // 不另列的子項目（含附帶權限）看它掛在哪個列出的項目上
        string? ListedOwner(UpgradeItem item)
        {
            var id = item.Parent ?? item.Owner;
            while (id is not null && !listed.ContainsKey(id))
                id = ctx.N.TryGetValue(id, out var up) ? up.Parent ?? up.Owner : null;
            return id;
        }
        foreach (var (id, item) in ctx.N)
        {
            var isNew = !ctx.C.ContainsKey(id);
            if (listed.TryGetValue(id, out var response))
            {
                if (!selected.Contains(id)) continue;
                if (isNew) { Collect(item, null); }
                else
                {
                    var props = Applied(response);
                    if (item.Section == "approvalFlows" && (props.Contains("nodes") || props.Contains("edges"))) props.Add("nodes");
                    Collect(item, props);
                }
                // 既有貢獻上的新欄位對貢獻權限的群組可看見
                if (isNew && item.Section == "fields" && item.Parent?.StartsWith("contribution:", StringComparison.Ordinal) == true)
                    used.UnionWith(ctx.N.Values.Where(p => p.Section == "permissions" && p.Owner == item.Parent).Select(p => p.GroupId!.Value));
            }
            else if (isNew && ListedOwner(item) is { } owner && selected.Contains(owner) && !ctx.C.ContainsKey(owner))
                Collect(item, null);
        }
        // 整合項目存的是宣告原文（群組代號），GroupRefs 只認 id：另外換成 id 算進來，只有整合通知用到的新群組才建得出來（#385）
        foreach (var d in ctx.New.Integrations.Where(d => selected.Contains($"integration:{d.Code}")))
            foreach (var code in AppUpgradePreviewer.NotifyGroups(d))
                if (ctx.PackageGroups.GetValueOrDefault(code) is { } id) used.Add(id);
        return used;
    }

    // ---- 屬性合併 ----

    /// <summary>這一項要寫的屬性：客戶改的（customerOnly）保留，其餘取新版（§6.3、§9.4）。</summary>
    private static HashSet<string> Applied(UpgradeItemResponse item) =>
        item.Properties.Where(p => p.Result != UpgradeClassifier.CustomerOnly).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>以現況為底，把要寫的屬性換成新版的值；多語屬性逐語系換，其他語系保留（§9.4）。屬性名稱同比對項目（camelCase）。</summary>
    internal static T Merge<T>(T current, T incoming, IReadOnlySet<string> props)
    {
        var cur = (JsonObject)JsonSerializer.SerializeToNode(current, TemplateJson.Options)!;
        var inc = (JsonObject)JsonSerializer.SerializeToNode(incoming, TemplateJson.Options)!;
        foreach (var prop in props) Set(cur, inc, prop);
        return cur.Deserialize<T>(TemplateJson.Options)!;
    }

    private static TemplateField MergeField(TemplateField? current, TemplateField incoming, IReadOnlySet<string> props)
    {
        if (current is null) return incoming;
        var cur = (JsonObject)JsonSerializer.SerializeToNode(current, TemplateJson.Options)!;
        var inc = (JsonObject)JsonSerializer.SerializeToNode(incoming, TemplateJson.Options)!;
        foreach (var prop in props)
        {
            if (!prop.StartsWith("config.", StringComparison.Ordinal)) { Set(cur, inc, prop); continue; }
            var name = prop["config.".Length..];
            if (cur["config"] is not JsonObject config) cur["config"] = config = new JsonObject();
            if (inc["config"] is JsonObject source && source[name] is { } value) config[name] = value.DeepClone();
            else config.Remove(name);
        }
        return cur.Deserialize<TemplateField>(TemplateJson.Options)!;
    }

    private static void Set(JsonObject cur, JsonObject inc, string prop)
    {
        var bar = prop.IndexOf('|');
        if (bar < 0)
        {
            if (inc[prop] is { } value) cur[prop] = value.DeepClone();
            else cur.Remove(prop);
            return;
        }
        var (name, locale) = (prop[..bar], prop[(bar + 1)..]);
        var target = Locales(cur[name]);
        if (Locales(inc[name])[locale] is { } text) target[locale] = text.DeepClone();
        else target.Remove(locale);
        cur[name] = target;
    }

    /// <summary>多語文字的 JSON：物件（語系 → 文字），只有繁中時可能寫成字串。</summary>
    private static JsonObject Locales(JsonNode? node) => node switch
    {
        JsonObject o => (JsonObject)o.DeepClone(),
        JsonValue v when v.TryGetValue<string>(out var s) => new JsonObject { [I18nText.FallbackLocale] = s },
        _ => new JsonObject()
    };

    private static I18nText MergeText(I18nText current, I18nText incoming, IReadOnlySet<string> props, string name)
    {
        var values = current.Values.ToDictionary(v => v.Key, v => v.Value);
        foreach (var prop in props.Where(p => p.StartsWith(name + "|", StringComparison.Ordinal)))
        {
            var locale = prop[(name.Length + 1)..];
            var text = incoming.Values.FirstOrDefault(v => v.Key == locale).Value;
            if (string.IsNullOrEmpty(text)) values.Remove(locale);
            else values[locale] = text;
        }
        return new I18nText(values.Select(x => KeyValuePair.Create(x.Key, x.Value)));
    }

    /// <summary>模組已有記錄：新加的必填欄位建成非必填並警告（§9.4、T13，同 MasterMerger）。</summary>
    private static TemplateField NotRequired(TemplateField f, List<string> warnings, LocaleContext lc)
    {
        if (JsonNode.Parse(f.Config.GetRawText()) is not JsonObject node || node["required"]?.GetValueKind() != JsonValueKind.True
            || UpgradeItems.IsDetail(node["relation"])) return f;
        node.Remove("required");
        warnings.Add($"「{f.Label.Resolve(lc)}」在新版是必填，模組已有記錄，加上時改成非必填");
        return f with { Config = JsonSerializer.SerializeToElement(node) };
    }

    /// <summary>附帶權限的稽核明細：這次新加的，舊值一律是 null（既有的權限列不動）。</summary>
    private static JsonObject Grant(string item, string property, JsonNode? value) =>
        new() { ["item"] = item, ["property"] = property, ["locale"] = null, ["old"] = null, ["new"] = value };

    private static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value);

    private static ServiceResult? Fail(ServiceResult r, string itemId)
    {
        if (r.IsSuccess) return null;
        if (r.IsForbidden) return r;
        if (r.IsNotFound) return ServiceResult.NotFound($"{itemId}：{r.Message}");
        if (r.IsConflict) return ServiceResult.Conflict($"{itemId}：{r.Message}");
        // 沒有逐欄錯誤的其他失敗：訊息掛在項目識別上，不變成空的 400（審查 S10）
        if (!r.IsInvalid) return ServiceResult.Invalid(new Dictionary<string, string[]> { [itemId] = [r.Message ?? AppMessages.UpgradeItemNotApplicable] });
        return ServiceResult.Invalid(r.Errors.ToDictionary(e => $"{itemId}.{e.Key}", e => e.Value));
    }

    // ---- 個別步驟 ----

    /// <summary>新加的欄位放在新版裡它前一個欄位的後面；前一個不在同一個區塊就放區塊最後（T7）。</summary>
    private async Task<ServiceResult?> PlaceAddedFieldsAsync(
        List<(string Module, string Block, TemplateField Field)> added, AppPackageData n, State s, CancellationToken ct)
    {
        foreach (var group in added.GroupBy(a => s.FieldBlock[s.Fields[$"{a.Module}.{a.Field.Code}"]]))
        {
            var blockId = group.Key;
            var order = s.Loaded.Values.SelectMany(m => m.Blocks).First(b => b.Id == blockId).Fields.OrderBy(f => f.Sequence).Select(f => f.Id).ToList();
            var before = order.ToList();
            foreach (var (module, blockCode, field) in group)
            {
                var id = s.Fields[$"{module}.{field.Code}"];
                var siblings = BlockOf(n, module, blockCode).Fields;
                var index = siblings.FindIndex(f => f.Code == field.Code);
                var previous = siblings.Take(index).Reverse().Select(f => s.Fields.GetValueOrDefault($"{module}.{f.Code}"))
                    .FirstOrDefault(pid => pid != 0 && order.Contains(pid) && pid != id);
                if (previous == 0) continue;
                order.Remove(id);
                order.Insert(order.IndexOf(previous) + 1, id);
            }
            if (order.SequenceEqual(before)) continue;
            var r = await sender.Send(new ReorderFieldsRequest(blockId, order), ct);
            if (!r.IsSuccess) return r;
        }
        return null;
    }

    private async Task<ServiceResult?> SaveViewAsync(
        UpgradeItemResponse item, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, State s, TemplateInstantiator.IdMap map, CancellationToken ct)
    {
        var module = item.Module!;
        var name = item.Id[$"view:{module}:".Length..];
        TemplateView? Find(AppPackageData p) => p.Modules.FirstOrDefault(m => m.Code == module)?.Views
            .FirstOrDefault(v => v.Name.Resolve(I18nText.FallbackLocale) == name);
        var incoming = Find(n)!;
        var current = Find(ctx.Current);
        var v = current is null ? incoming : Merge(current, incoming, Applied(item));
        long Field(string code) => map.Fields[TemplateGraph.Qualify(module, code)];
        JsonElement? filter = v.Filter is { ValueKind: JsonValueKind.Object } raw
            ? JsonSerializer.SerializeToElement(map.Condition(module, CustomerOptionValues(module, JsonNode.Parse(raw.GetRawText()), n, s))) : null;
        var columns = v.Columns.Select(Field).ToList();
        var sort = v.Sort.Select(x => new ViewSort(Field(x.Field), x.Order)).ToList();
        var tm = n.Modules.First(m => m.Code == module);
        JsonElement? board = v.Board is { } b ? TemplateInstantiator.BoardConfig(tm, b, _ => true, map) : null;
        if (current is null)
            return Fail(await sender.Send(new CreateViewRequest(s.Modules[module].Key, v.Name, Shared: true, columns, filter, sort, v.IsDefault, v.Display, board, v.MineOnly ?? false), ct), item.Id);
        var existing = (await views.ListByScopeAsync(s.Modules[module].Id, null, ct)).First(x => x.NameI18n.Resolve(I18nText.FallbackLocale) == name);
        return Fail(await sender.Send(new UpdateViewRequest(existing.Id, v.Name, columns, filter, sort, v.IsDefault, v.Display, board, v.MineOnly ?? false), ct), item.Id);
    }

    /// <summary>
    /// 客戶保留的條件用了客戶自己加的下拉欄位（新版沒有這個欄位）：選項值 opt_&lt;代號&gt; 先換回 opt_&lt;id&gt;。
    /// IdMap 只認新版裡的下拉欄位，不先換的話條件值會原樣留著、被檢視驗證擋下。
    /// </summary>
    private static JsonNode? CustomerOptionValues(string module, JsonNode? node, AppPackageData n, State s)
    {
        if (node is not JsonObject obj) return node;
        if (obj.Count == 1 && obj.First() is { Key: "all" or "any", Value: JsonArray children } group)
            return new JsonObject { [group.Key] = new JsonArray(children.Select(c => CustomerOptionValues(module, c?.DeepClone(), n, s)).ToArray()) };
        if (obj["field"] is not JsonValue fv || !fv.TryGetValue<string>(out var code) || FieldOf(n, $"{module}.{code}") is not null
            || !s.Fields.TryGetValue($"{module}.{code}", out var fieldId)
            || s.Loaded[module].Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId) is not { Type: FieldType.Enum or FieldType.MultiEnum })
            return obj;
        JsonNode? Convert(JsonNode? value) => value switch
        {
            JsonArray array => new JsonArray(array.Select(e => Convert(e)).ToArray()),
            JsonValue x when x.TryGetValue<string>(out var text) && text.StartsWith("opt_", StringComparison.Ordinal)
                && s.Options.TryGetValue($"{module}.{text["opt_".Length..]}", out var id) => JsonValue.Create($"opt_{id}"),
            _ => value?.DeepClone()
        };
        obj["value"] = Convert(obj["value"]);
        return obj;
    }

    private async Task<ServiceResult?> AttachPermissionsAsync(
        AppPackageData n, State s, List<ContributionInput> contributions, List<UpgradeItemResponse> added, IReadOnlyDictionary<string, long> groupIds,
        List<JsonObject> grants, CancellationToken ct)
    {
        var newFields = contributions.SelectMany(c => c.Fields.Select(f => $"{c.Prefix}.{f.Code}")).ToHashSet(StringComparer.Ordinal);
        // 只有這次新加的選項（既有欄位上的、新欄位底下的）帶選項範圍；既有選項的範圍一筆都不動（Q5、審查 M1）
        var newOptions = added.Where(i => i.Section == "options").Select(i => i.Id["option:".Length..]).ToHashSet(StringComparer.Ordinal);
        foreach (var f in contributions.SelectMany(c => c.Fields.Select(f => (c.Prefix, f))))
            foreach (var o in f.f.Options) newOptions.Add($"{f.Prefix}.{o.Code}");
        var access = n.FieldAccess.Where(a => newFields.Contains(a.Field) && groupIds.ContainsKey(a.Group)).ToList();
        var scopes = n.OptionScopes.Where(o => newOptions.Contains(o.Option) && s.Options.ContainsKey(o.Option)).ToList();
        // 新增的履約欄位和既有欄位加總同一批單據時，各群組繼承既有欄位最嚴的限制，不然從新欄位推得回被隱藏的數字（ac2r 設計 §18）
        var inherits = newFields.Where(f => s.Loaded.ContainsKey(Split(f).Module))
            .Select(f => (Field: f, From: UpgradeItems.SameSourceTotals(n, f).Where(x => !newFields.Contains(x) && s.Fields.ContainsKey(x)).Select(x => s.Fields[x]).ToHashSet()))
            .Where(x => x.From.Count > 0).ToList();
        foreach (var moduleCode in access.Select(a => Split(a.Field).Module).Concat(scopes.Select(o => Split(o.Option).Module))
                     .Concat(inherits.Select(x => Split(x.Field).Module)).Distinct())
        {
            var module = s.Loaded[moduleCode];
            var rows = await permissions.LoadModuleRowsAsync(module, ct);
            var fieldRows = rows.FieldPermissions.ToList();
            // 多個套件群組對到同一個客戶群組：取最嚴，隱藏優先於唯讀（同開啟）
            foreach (var g in access.Where(a => Split(a.Field).Module == moduleCode).GroupBy(a => (Field: s.Fields[a.Field], Group: groupIds[a.Group])))
            {
                var fieldAccess = MasterFieldRestrictions.Tighten(fieldRows, g.Key.Field, g.Key.Group, g.Select(a => a.Access));
                grants.Add(Grant($"fieldAccess:{g.First().Field}:{g.Key.Group}", "access", JsonValue.Create(fieldAccess.ToString())));
            }
            foreach (var (field, from) in inherits.Where(x => Split(x.Field).Module == moduleCode))
                foreach (var g in rows.FieldPermissions.Where(x => from.Contains(x.FieldId)).GroupBy(x => x.GroupId))
                {
                    var id = s.Fields[field];
                    var hidden = g.Any(x => x.Access == FieldAccess.Hidden) || fieldRows.Any(x => x.FieldId == id && x.GroupId == g.Key && x.Access == FieldAccess.Hidden);
                    fieldRows.RemoveAll(x => x.FieldId == id && x.GroupId == g.Key);
                    fieldRows.Add(new FieldPermission { FieldId = id, GroupId = g.Key, Access = hidden ? FieldAccess.Hidden : FieldAccess.ReadOnly });
                    grants.Add(Grant($"fieldAccess:{field}:{g.Key}", "access", JsonValue.Create((hidden ? FieldAccess.Hidden : FieldAccess.ReadOnly).ToString())));
                }
            var optionRows = rows.OptionScopes.ToList();
            foreach (var scope in scopes.Where(o => Split(o.Option).Module == moduleCode))
            {
                var gids = scope.Groups.Where(groupIds.ContainsKey).Select(g => groupIds[g]).Distinct().Order().ToList();
                foreach (var gid in gids)
                    if (!optionRows.Any(x => x.OptionId == s.Options[scope.Option] && x.GroupId == gid))
                        optionRows.Add(new FieldOptionScope { OptionId = s.Options[scope.Option], GroupId = gid });
                if (gids.Count > 0) grants.Add(Grant($"optionScope:{scope.Option}", "groups", ToNode(gids)));
            }
            await permissions.ReplaceModuleRowsAsync(module, rows with { FieldPermissions = fieldRows, OptionScopes = optionRows }, ct);
            // 「不提供給 AI」同理
            var fieldsById = module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
            foreach (var (field, from) in inherits.Where(x => Split(x.Field).Module == moduleCode && x.From.Any(id => fieldsById.GetValueOrDefault(id)?.ExcludeFromAi == true)))
                if (await sender.Send(new FieldService.Commands.SetFieldAiExclusion.SetFieldAiExclusionRequest(s.Fields[field]), ct) is { IsSuccess: false } refused) return refused;
        }
        await uow.CommitAsync(ct);
        return null;
    }

    private async Task RestrictNewFieldsAsync(List<(AppContribution Decl, ContributionInput Input, bool Fresh)> contributed, State s, CancellationToken ct)
    {
        foreach (var (_, input, _) in contributed.Where(x => x.Input.Fields.Count > 0))
        {
            var ids = input.Fields.Select(f => $"{input.Prefix}.{f.Code}").Where(s.Fields.ContainsKey).Select(x => s.Fields[x]).ToHashSet();
            foreach (var field in (await modules.GetByKeyAsync(input.ModuleKey, includeChildren: true, ct))!.Blocks.SelectMany(b => b.Fields).Where(f => ids.Contains(f.Id)))
                field.VisibilityRestricted = true;
        }
        if (contributed.Count > 0) await uow.CommitAsync(ct);
    }

    /// <summary>
    /// 貢獻的附帶權限（Q12、§9.1 第 7 步，同開啟的 RecordGrantsAsync）：新貢獻的模組權限寫本應用程式名下的來源記錄（GrantSource.App）；
    /// 新的貢獻欄位標「限定可見」、替貢獻映射到的群組補可見列，貢獻的欄位例外照寫。有效值最後由 MasterLifecycle 重算。
    /// </summary>
    private async Task ContributionGrantsAsync(
        App app, List<(AppContribution Decl, ContributionInput Input, bool Fresh)> contributed, GroupMap.MasterGrantPlan shares, State s, IReadOnlyDictionary<string, long> groupIds,
        List<JsonObject> grants, CancellationToken ct)
    {
        foreach (var (c, input, fresh) in contributed)
        {
            var module = (await modules.GetByKeyAsync(input.ModuleKey, includeChildren: true, ct))!;
            var mapped = c.Permissions.Where(p => groupIds.TryGetValue(p.Group, out var id) && shares.Gives(module.Id, id)).ToList();
            if (fresh)
            {
                await masterGrants.GrantAsync(GrantSource.App, app.Id, module.Id, mapped.Select(p => (groupIds[p.Group], p.Privileges, p.Scope ?? DataScope.All)), ct);
                foreach (var p in mapped)
                    grants.Add(Grant($"permission:{input.Prefix}:{groupIds[p.Group]}", "privileges",
                        JsonSerializer.SerializeToNode(new { p.Privileges, p.Scope }, TemplateJson.Options)));
            }
            var names = input.Fields.Select(f => $"{input.Prefix}.{f.Code}").ToHashSet(StringComparer.Ordinal);
            var fieldIds = names.Where(s.Fields.ContainsKey).Select(x => s.Fields[x]).ToHashSet();
            if (fieldIds.Count == 0) continue;
            var visibleTo = MasterGrants.ContributionVisibleTo(mapped, g => groupIds.TryGetValue(g, out var id) ? id : null);
            var existing = await shared.ListFieldGrantsAsync(fieldIds, ct);
            foreach (var field in module.Blocks.SelectMany(b => b.Fields).Where(f => fieldIds.Contains(f.Id)))
            {
                foreach (var group in visibleTo.Where(g => shares.Shows(field.Id, g) && !existing.Any(x => x.FieldId == field.Id && x.GroupId == g && x.AppId == app.Id)))
                {
                    shared.AddFieldGrant(new FieldGrant { SourceKind = GrantSource.App, FieldId = field.Id, GroupId = group, AppId = app.Id });
                    grants.Add(Grant($"fieldGrant:{s.Fields.First(x => x.Value == field.Id).Key}:{group}", "visible", JsonValue.Create(true)));
                }
            }
            module.TouchVersion(user.UserId, time.Now);
            // 寫規劃後的級別（同開啟）：接回的欄位可能降級或不寫，真正新建的一律照宣告，整組不給時也寫
            var access = c.FieldAccess.Where(a => names.Contains(a.Field) && groupIds.ContainsKey(a.Group))
                .GroupBy(a => (Field: s.Fields[a.Field], Group: groupIds[a.Group])).ToList();
            if (access.Count > 0)
            {
                var rows = await permissions.LoadModuleRowsAsync(module, ct);
                var list = rows.FieldPermissions.ToList();
                foreach (var g in access)
                {
                    if (shares.Access(g.Key.Field, g.Key.Group, MasterFieldRestrictions.Strictest(g.Select(a => a.Access))) is not { } allowed) continue;
                    var fieldAccess = MasterFieldRestrictions.Tighten(list, g.Key.Field, g.Key.Group, [allowed]);
                    grants.Add(Grant($"fieldAccess:{g.First().Field}:{g.Key.Group}", "access", JsonValue.Create(fieldAccess.ToString())));
                }
                await permissions.ReplaceModuleRowsAsync(module, rows with { FieldPermissions = list }, ct);
            }
            if (input.ReattachBlockId is null) await lifecycle.ResequenceBlocksAsync(module.Id, ct);
        }
        if (contributed.Count > 0) await uow.CommitAsync(ct);
    }

    /// <summary>
    /// 貢獻對主檔基本欄位的收緊（pb0）：既有貢獻只寫勾選的項目（項目 id 用比對時的群組 id），新貢獻帶的全部寫；
    /// 先解析、驗完全部主檔模組（以資料庫裡的主檔模組查標題欄位、標題樣板與事件守衛），任一筆命中就整筆 409、什麼都不寫；
    /// 驗完才寫，同一個主檔模組只替換一次權限。
    /// </summary>
    private async Task<ServiceResult?> BaseFieldRestrictionsAsync(
        App app, AppPackageData n, IReadOnlyDictionary<string, UpgradeItem> newItems, IReadOnlyDictionary<string, long?> packageGroups,
        List<UpgradeItemResponse> chosen, List<(AppContribution Decl, ContributionInput Input, bool Fresh)> contributed, GroupMap.MasterGrantPlan shares, InstantiationSeeds masterSeeds,
        IReadOnlyDictionary<string, long> groupIds, List<JsonObject> grants, CancellationToken ct)
    {
        var picked = chosen.Where(i => newItems.TryGetValue(i.Id, out var item) && item.BaseFieldRestriction).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var plan = new Dictionary<long, (Module Module, List<(long FieldId, long GroupId, FieldAccess Access, string Audit)> Declared)>();
        foreach (var c in n.Contributions)
        {
            var symbol = $"{c.Master}/{c.Module}";
            if (!masterSeeds.Modules.TryGetValue(symbol, out var host)) continue;
            var fresh = contributed.Any(x => x.Fresh && x.Input.Prefix == symbol);
            var own = c.Fields.Select(f => $"{symbol}.{f.Code}").ToHashSet(StringComparer.Ordinal);
            var declared = new List<(long FieldId, long GroupId, FieldAccess Access, string Audit)>();
            foreach (var a in c.FieldAccess.Where(a => !own.Contains(a.Field) && groupIds.ContainsKey(a.Group)))
            {
                if (!fresh && !picked.Contains($"fieldAccess:{a.Field}:{packageGroups.GetValueOrDefault(a.Group)}")) continue;
                // 預覽之後主檔欄位被刪：解析不到就整筆擋（fail closed），畫面重新預覽
                if (!masterSeeds.Fields.TryGetValue(a.Field, out var fieldId)) return ServiceResult.Conflict(AppMessages.UpgradeStale, AppMessages.UpgradeStaleCode);
                if (shares.Access(fieldId, groupIds[a.Group], a.Access) is { } allowed) declared.Add((fieldId, groupIds[a.Group], allowed, $"fieldAccess:{a.Field}:{groupIds[a.Group]}"));
            }
            if (declared.Count == 0) continue;
            if (plan.TryGetValue(host.Id, out var entry)) entry.Declared.AddRange(declared);
            else plan[host.Id] = ((await modules.GetByIdAsync(host.Id, includeChildren: true, ct))!, declared);
        }
        // 驗完全部再寫：寫到一半才擋，前面加的授權列沒存，寫入許可結束時會丟例外（回 500 而不是 409，審查必修 3）
        foreach (var (module, declared) in plan.Values)
            if (await restrictions.CheckAsync(module, declared.Select(d => (d.FieldId, d.GroupId, d.Access)), ct) is { } error)
                return ServiceResult.Conflict(error);
        foreach (var (module, declared) in plan.Values)
        {
            if (await restrictions.ApplyAsync(app, module, declared.Select(d => (d.FieldId, d.GroupId, d.Access)).ToList(), ct) is { } error)
                return ServiceResult.Conflict(error);
            foreach (var g in declared.GroupBy(d => d.Audit))
                grants.Add(Grant(g.Key, "access", JsonValue.Create(MasterFieldRestrictions.Strictest(g.Select(x => x.Access)).ToString())));
        }
        if (plan.Count > 0) await uow.CommitAsync(ct);
        return null;
    }

    /// <summary>
    /// 整合（§9.6.2 整合、T40）：安裝過的（不論目前是否在跑）先把安裝項目改成新宣告並登記；沒安裝過的只換宣告，之後安裝時照新宣告。
    /// 新整合補 AppIntegration 列（內建的預設啟用、匯入的要管理員逐一啟用，同開啟）。宣告從新版取整份。
    /// </summary>
    private async Task<ServiceResult?> ApplyIntegrationsAsync(
        App app, List<UpgradeItemResponse> items, AppPackageData n, IReadOnlyDictionary<string, long> groupIds, List<(string AppKey, string Code)> touched,
        List<Integrations.IntegrationReconciler.Borrower> borrowers, CancellationToken ct)
    {
        var replaced = new List<AppIntegrationDecl>();
        var rows = (await apps.ListIntegrationsAsync(ct)).Where(r => r.AppId == app.Id).ToList();
        var appList = await apps.ListAsync(ct);
        // 照新版宣告的相依順序套（#518）：已安裝的整合在這裡就補新欄位，追溯別的整合新欄位的要排在後面；touched 的順序也是最後調和的順序
        var ordered = Integrations.IntegrationReconciler.Order(
            items.Select(item => (Item: item, Decl: n.Integrations.FirstOrDefault(d => d.Code == item.Id["integration:".Length..]))),
            x => new Integrations.IntegrationOrder.Node(app.Key, x.Decl));
        // 宣告互相引用時上面排不出先後（引用已經在的欄位也算一條）：已安裝的以預覽列的相依為準，預覽說能一起勾的才一定套得成（#552）
        ordered = Integrations.IntegrationOrder.Arrange(ordered, x => x.Item.Id, x => x.Item.DependsOn);
        // 沒列出、但引用的欄位可能換了登記的整合（#557，含別的應用程式的）：套用前先記下它們現在接在哪裡
        borrowers.AddRange(await BorrowersAsync(app, ordered.Select(x => x.Item.Id["integration:".Length..]).ToHashSet(StringComparer.Ordinal), appList, ct));
        // 新宣告拿掉的欄位先全部取消登記，再逐一套用：欄位搬到另一個整合時新舊登記會並存，引用它的會依代號順序綁到舊欄位（#552 複審）
        foreach (var (_, declared) in ordered)
            if (declared is not null && rows.FirstOrDefault(r => r.Code == declared.Code && r.Installed) is { } row
                && Integrations.IntegrationRegistry.Items(row) is { } registered
                && registered.Fields.Where(f => declared.Fields.Any(x => x.Module == f.Module && x.Code == f.Code)).ToList() is var kept
                && kept.Count < registered.Fields.Count)
                Integrations.IntegrationRegistry.Save(row, registered with { Fields = kept });
        await uow.CommitAsync(ct);
        foreach (var (item, declared) in ordered)
        {
            if (declared is not { } decl) continue;
            var code = decl.Code;
            var row = rows.FirstOrDefault(r => r.Code == code);
            // 宣告讀不出來的這次以新版重建：先前因此受阻的當成暫停，後面的調和照完整的安裝檢查恢復；別的原因受阻的照舊要管理員重試
            if (row is not null && Integrations.IntegrationRegistry.Read(app, row).Decl is null)
            {
                if (!Integrations.IntegrationRegistry.Rebuildable(app, row)) return ServiceResult.Conflict(Integrations.IntegrationRegistry.Unreadable(app, row));
                if (row.Status == Integrations.IntegrationStatus.Blocked && row.Reason == MessageText.Get(null, MessageText.IntegrationDeclarationUnreadable))
                    (row.Status, row.Reason) = (Integrations.IntegrationStatus.Suspended, null);
            }
            if (row is { Installed: true } && await integrations.UpgradeInstalledAsync(app, row, decl, appList, ct, groups: groupIds) is { } failure)
                return ServiceResult.Invalid(new Dictionary<string, string[]> { [item.Id] = [failure] });
            replaced.Add(decl);
            if (row is null)
            {
                var builtIn = app.Source == AppPackageSource.BuiltIn;
                apps.AddIntegration(new AppIntegration
                {
                    AppId = app.Id, Code = code, Enabled = builtIn,
                    Status = builtIn ? Integrations.IntegrationStatus.Waiting : Integrations.IntegrationStatus.Disabled
                });
            }
            touched.Add((app.Key, code));
        }
        // 沒勾到的、讀不出來的宣告照留，不拿新的清單蓋掉
        Integrations.IntegrationRegistry.Replace(app, replaced);
        await uow.CommitAsync(ct);
        return null;
    }

    /// <summary>
    /// 這次不套用、但引用別的整合宣告的欄位的已安裝整合（#557），連同它們套用前解析出來的結果。
    /// 擁有者關閉中的也列：現在不能改它的模組，先記下來，重新開啟時才接（#574）。
    /// </summary>
    private async Task<List<Integrations.IntegrationReconciler.Borrower>> BorrowersAsync(
        App app, HashSet<string> applying, List<App> appList, CancellationToken ct)
    {
        var all = await apps.ListIntegrationsAsync(ct);
        var byId = appList.ToDictionary(a => a.Id);
        var declared = all.Select(r => Integrations.IntegrationRegistry.Declaration(byId[r.AppId], r.Code)).ToList();
        var borrowed = Integrations.IntegrationOrder.BorrowedFields(
            all.Select((r, i) => new Integrations.IntegrationOrder.Node(byId[r.AppId].Key, declared[i])).ToList());
        var result = new List<Integrations.IntegrationReconciler.Borrower>();
        for (var i = 0; i < all.Count; i++)
            if (all[i] is { Installed: true } row && declared[i] is { } decl && borrowed[i].Count > 0
                && byId[row.AppId] is var owner && !(row.AppId == app.Id && applying.Contains(row.Code))
                && borrowed[i].Select(b => b.Symbol).ToList() is var symbols
                && await integrations.WiringAsync(owner, row, decl, symbols, appList, ct) is { } before)
                result.Add(new(owner.Id, row.Code, symbols, before));
        return result;
    }

    private async Task<ServiceResult?> SaveReportsAsync(
        App app, List<UpgradeItemResponse> items, AppPackageData n, AppUpgradePreviewer.CompareContext ctx, State s, InstantiationSeeds masterSeeds,
        IReadOnlyDictionary<string, long> groupIds, List<string> warnings, CancellationToken ct)
    {
        // 主檔模組上的報表（T60、A74）：模組、欄位、選項連主檔符號一起找（同開啟），型別找不到套件的就看資料庫的欄位
        var seeds = Seeds(s, masterSeeds);
        var typeById = s.Loaded.Values.SelectMany(m => m.Blocks).SelectMany(b => b.Fields).GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.First().Type);
        var packageTypes = AppReportCodec.TypesOf(n.Modules);
        // 別的應用程式（主檔）的欄位：報表條件的型別與選項歸屬看資料庫（最終審查必修 2，同開啟）
        var foreign = new Dictionary<long, Field>();
        foreach (var symbol in seeds.Fields.Keys.Where(k => k.Contains('/')).Select(TemplateQualified.ModuleOf).OfType<string>().Distinct(StringComparer.Ordinal))
            if (seeds.Modules.TryGetValue(symbol, out var fm) && await modules.GetByKeyAsync(fm.Key, includeChildren: true, ct) is { } foreignModule)
                foreach (var f in foreignModule.Blocks.SelectMany(b => b.Fields)) foreign.TryAdd(f.Id, f);
        var lookups = new AppReportCodec.Lookups(
            code => seeds.Modules.TryGetValue(code, out var m) ? m.Key : null,
            name => seeds.Fields.TryGetValue(name, out var id) ? id : null,
            name => seeds.Options.TryGetValue(name, out var id) ? id : null,
            name => packageTypes(name) ?? (seeds.Fields.TryGetValue(name, out var id) && typeById.TryGetValue(id, out var t) ? t : null),
            FieldById: id => foreign.GetValueOrDefault(id));
        ServiceResult? failed;
        foreach (var item in items)
        {
            var code = item.Id["report:".Length..];
            var incoming = n.Reports.First(r => r.Code == code);
            var current = ctx.Current.Reports.FirstOrDefault(r => r.Code == code);
            var props = Applied(item);
            var report = current is null ? incoming : Merge(current, incoming, props);
            if (current is not null && props.Contains("definition"))
                report = report with { Definition = KeepMeasureLabels(current.Definition, BaseDefinition(ctx, item.Id), report.Definition) };
            var (definition, errors) = AppReportCodec.ToDefinition(report.Definition, lookups);
            if (definition is null) return ServiceResult.Invalid(new Dictionary<string, string[]> { [$"{item.Id}.definition"] = [.. errors] });
            long reportId;
            if (current is null)
            {
                var created = await sender.Send(new CreateReportRequest(report.Name, definition), ct);
                if (Fail(created, item.Id) is { } f) return f;
                reportId = ((ReportDetail)created.Data!).Id;
                app.Reports.Add(new AppReport { AppId = app.Id, Code = code, ReportId = reportId });
            }
            else reportId = app.Reports.First(r => r.Code == code).ReportId;
            var shares = incoming.ShareWith.Where(groupIds.ContainsKey).Select(g => groupIds[g]).Distinct().ToList();
            if (incoming.ShareWith.Count > shares.Count && (current is null || props.Contains("shareWith")))
                warnings.Add($"報表「{report.Name.Resolve(I18nText.FallbackLocale)}」有分享群組沒有對應，已略過");
            if (current is null)
            {
                if (shares.Count > 0 && Fail(await sender.Send(new SetReportSharesRequest(reportId, shares), ct), item.Id) is { } shareFailure)
                    return shareFailure;
                continue;
            }
            if ((failed = await UpdateExistingReportAsync(reportId, item.Id, report.Name, definition, props, shares, ct)) is not null) return failed;
        }
        return null;
    }

    /// <summary>
    /// 套用新版定義時保留客戶自己的量值名稱（kr3 審查 R1、複審 R2）。只保留同時符合下列條件的現況名稱：
    /// 新版那個量值沒寫名稱；現況有同 Id、種類／欄位／條件都相同的量值；而且現況的名稱**相對基準是客戶新增或改寫的**
    /// （基準同 Id 的量值沒有名稱、或名稱不同）。名稱和基準一樣＝套件原本就帶、客戶沒動，跟著新版走（新版拿掉就拿掉）。
    /// 新版有寫名稱就用新版的。<paramref name="baseline"/> 是基準的定義（已正規化的 JSON）；沒有基準時現況名稱一律視為客戶的。
    /// </summary>
    internal static AppReportDefinition KeepMeasureLabels(AppReportDefinition current, JsonNode? baseline, AppReportDefinition incoming)
    {
        static string Shape(AppReportMeasure m) => JsonSerializer.Serialize(m with { Label = null }, TemplateJson.Options);
        static string? LabelText(JsonNode? label) => label?.ToJsonString();
        var baseLabels = (baseline?["measures"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(m => m["id"] is JsonValue)
            .GroupBy(m => m["id"]!.GetValue<string>())
            .ToDictionary(g => g.Key, g => LabelText(g.First()["label"]));
        bool FromCustomer(AppReportMeasure c)
        {
            if (baseline is null) return true;
            var cur = UpgradeItems.Normalize(JsonSerializer.SerializeToNode(c, TemplateJson.Options))?["label"];
            return !baseLabels.TryGetValue(c.Id, out var b) || b != LabelText(cur);
        }
        var labels = current.Measures.Where(m => m?.Label is not null).GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());
        return incoming with
        {
            Measures = incoming.Measures.Select(m =>
                m is { Label: null } && labels.TryGetValue(m.Id, out var c) && Shape(c) == Shape(m) && FromCustomer(c) ? m with { Label = c.Label } : m).ToList(),
        };
    }

    /// <summary>積木包格式不帶量值的小數位數（#153）：同 Id、種類、欄位的量值沿用現況的設定，套件更新不洗掉。</summary>
    public static ReportDefinition KeepMeasureDecimals(ReportDefinition current, ReportDefinition incoming) => incoming with
    {
        Measures = [.. incoming.Measures.Select(m => m.Decimals is null
            && current.Measures.FirstOrDefault(c => c.Id == m.Id && c.Kind == m.Kind && c.Field == m.Field) is { Decimals: { } kept }
            ? m with { Decimals = kept } : m)]
    };

    /// <summary>基準裡這個報表的 definition（正規化 JSON）；沒有基準或基準沒有這份報表時 null。</summary>
    private static JsonNode? BaseDefinition(AppUpgradePreviewer.CompareContext ctx, string itemId) =>
        ctx.Baseline is not null && ctx.B.TryGetValue(itemId, out var b) ? b.Props.GetValueOrDefault("definition") : null;

    /// <summary>
    /// 既有報表：直接寫實體，不經 UpdateReport／SetReportShares（兩者只讓擁有者改）。套用者是系統管理員，不必是擁有者；
    /// 定義照樣走報表驗證，擁有者不變（§9.4、審查 M3）。
    /// </summary>
    private async Task<ServiceResult?> UpdateExistingReportAsync(
        long reportId, string itemId, I18nText name, ReportDefinition definition, IReadOnlySet<string> props, List<long> shares, CancellationToken ct)
    {
        var entity = await reports.GetAsync(reportId, ct);
        if (entity is null) return ServiceResult.NotFound($"{itemId}：{ReportRules.ReportNotFound}");
        if (props.Any(p => p != "shareWith"))
        {
            // 名稱是以現況為底、逐語系換成新版（Merge）：客戶自己補的譯名保留；套件文字只要求繁中（PackageTextScope）
            var (valid, failure) = await reportValidator.ValidateAsync(
                name, entity.NameI18n, definition, ct,
                ReportDefinition.Parse(entity.DefinitionJson).TopN?.N, ReportDefinition.Parse(entity.DefinitionJson).Layout?.Lines?.Count);
            if (valid is null) return Fail(failure!, itemId);
            entity.NameI18n = name.Compacted();
            // 沒套用定義變更就不重寫定義（kr3 審查 R1）：經套件轉換重建可能丟掉套件格式沒有的設定
            if (props.Contains("definition"))
                entity.DefinitionJson = ReportDefinition.Serialize(KeepMeasureDecimals(ReportDefinition.Parse(entity.DefinitionJson), valid));
        }
        if (props.Contains("shareWith"))
        {
            // 只動差異：同一個 key 先刪再加會讓追蹤中的實體衝突（同 SetReportShares）
            entity.Shares.RemoveAll(x => !shares.Contains(x.GroupId));
            foreach (var id in shares.Where(id => entity.Shares.All(x => x.GroupId != id)))
                entity.Shares.Add(new ReportShare { ReportId = entity.Id, GroupId = id });
        }
        entity.RowVersion = Guid.NewGuid().ToString();
        entity.StampModified(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        return null;
    }

    // ---- 基準與稽核 ----

    /// <summary>
    /// 基準整份換成新版原文，不論勾了哪些（§9.2）；群組對應補上這次的；略過紀錄換成這次可勾沒勾的項目（記當時客戶的值與新版的值）。
    /// </summary>
    private void WriteBaseline(App app, SourcedPackage candidate, AppUpgradePreviewer.CompareContext ctx, AppUpgradePreviewer.Comparison mine,
        IReadOnlySet<string> selected, IReadOnlyDictionary<string, long> groupIds)
    {
        var baseline = ctx.Baseline ?? new AppBaseline { AppId = app.Id };
        var map = ctx.Baseline is null ? new Dictionary<string, long?>()
            : JsonSerializer.Deserialize<Dictionary<string, long?>>(ctx.Baseline.GroupMapJson) ?? [];
        foreach (var g in mine.Groups) map[g.Code] = groupIds.TryGetValue(g.Code, out var id) ? id : null;
        foreach (var g in ctx.New.Groups.Where(g => !map.ContainsKey(g.Code))) map[g.Code] = groupIds.TryGetValue(g.Code, out var id) ? id : null;
        var skipped = mine.Items.Where(i => i.Applicable && !selected.Contains(i.Id))
            .Select(i => new SkippedItem(i.Id, i.Properties.Where(p => p.Result != UpgradeClassifier.CustomerOnly)
                .ToDictionary(p => p.Key, p => new SkippedValue(p.Current?.DeepClone(), p.New?.DeepClone()))))
            .OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
        baseline.PackageJson = candidate.Original ?? JsonSerializer.Serialize(candidate.Package, TemplateJson.Options);
        baseline.GroupMapJson = JsonSerializer.Serialize(map.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value));
        baseline.SkippedJson = JsonSerializer.Serialize(skipped);
        baseline.CapturedTime = time.Now;
        if (ctx.Baseline is null) apps.AddBaseline(baseline);
        else apps.UpdateBaseline(baseline);
    }

    /// <summary>稽核（§9.3）：摘要帶版號與數量，逐項記舊值 → 新值；放不下時拆成多筆 app.upgrade.items（同一個請求），不截斷（T25）。</summary>
    /// <param name="masterApplied">一起套用的主檔項目數：只有主檔有新版時，這一筆的套用數只算主檔的，逐項明細在主檔那幾筆（T55）。
    /// 套用數與略過數（skippedCount 由呼叫端加上主檔的略過數）都含主檔，口徑一致（§9.6.3）。</param>
    private void WriteAudit(App app, string from, List<UpgradeItemResponse> chosen, int skippedCount, List<JsonObject> grants, int masterApplied = 0)
    {
        var applied = chosen.Count + masterApplied;
        var summary = messages.Get(requestLocale.SystemDefault, MessageText.AppUpgradeSummary, from, app.PackageVersion, applied, skippedCount);
        var entries = Entries(chosen, grants);
        audit.Target(app.Key, app.NameI18n.Resolve(requestLocale.SystemDefault));
        audit.Detail("summary", summary);
        audit.Detail("from", from);
        audit.Detail("to", app.PackageVersion);
        audit.Detail("applied", applied);
        audit.Detail("skipped", skippedCount);
        if (JsonSerializer.Serialize(entries).Length <= AuditBudget) { audit.Detail("items", entries); return; }
        audit.Detail("itemParts", WriteParts(app, entries));
    }

    private const int AuditBudget = AuditLogEntry.SummaryMax - 2000;

    private static List<JsonObject> Entries(List<UpgradeItemResponse> chosen, List<JsonObject> grants) =>
        chosen.SelectMany(i => i.Properties.Where(p => p.Result != UpgradeClassifier.CustomerOnly)
            .Select(p => new JsonObject { ["item"] = i.Id, ["property"] = p.Name, ["locale"] = p.Locale, ["old"] = p.Current?.DeepClone(), ["new"] = p.New?.DeepClone() }))
            .Concat(grants).Select(e => Fit(e, AuditBudget)).ToList();

    /// <summary>
    /// 一起更新的主檔另記一筆 app.upgrade（目標是主檔，和應用程式那筆同一個請求，§9.6.3 稽核）；明細放不下時同樣拆成 app.upgrade.items。
    /// </summary>
    private void WriteMasterAudit(App master, string from, List<UpgradeItemResponse> chosen, int skippedCount, List<JsonObject> grants)
    {
        var entries = Entries(chosen, grants);
        var detail = new JsonObject
        {
            ["summary"] = messages.Get(requestLocale.SystemDefault, MessageText.AppUpgradeSummary, from, master.PackageVersion, chosen.Count, skippedCount),
            ["from"] = from, ["to"] = master.PackageVersion, ["applied"] = chosen.Count, ["skipped"] = skippedCount
        };
        if (JsonSerializer.Serialize(entries).Length <= AuditBudget) detail["items"] = new JsonArray([.. entries]);
        else detail["itemParts"] = WriteParts(master, entries);
        auditLog.Add(new AuditEntry("app.upgrade", AuditResult.Success, AuditTargets.App, master.Key, master.NameI18n.Resolve(requestLocale.SystemDefault),
            Summary: detail.ToJsonString()));
    }

    /// <summary>
    /// 主檔用內建新版升級、而客戶有再匯入的合併副本時，副本改寫成「內建新版合併舊副本」（T38、§7.1）：和基準存同一份文字，
    /// 主檔日後被刪除、再自動開啟時開到的是新版加上客戶補的欄位。
    /// </summary>
    private async Task RewriteMergedCopyAsync(App master, SourcedPackage candidate, CancellationToken ct)
    {
        if (candidate.Source != AppPackageSource.BuiltIn || await packageRows.GetByKeyAsync(master.Key, ct) is not { } row) return;
        row.Json = candidate.Original ?? JsonSerializer.Serialize(candidate.Package, TemplateJson.Options);
        row.Version = candidate.Package.Manifest.Version;
        packageRows.Update(row);
    }

    private int WriteParts(App app, List<JsonObject> entries)
    {
        const int budget = AuditBudget;
        var chunks = new List<List<JsonObject>> { new() };
        var size = 0;
        foreach (var e in entries)
        {
            var length = e.ToJsonString().Length + 1;
            if (size + length > budget && chunks[^1].Count > 0) { chunks.Add([]); size = 0; }
            chunks[^1].Add(e);
            size += length;
        }
        for (var k = 0; k < chunks.Count; k++)
            auditLog.Add(new AuditEntry("app.upgrade.items", AuditResult.Success, AuditTargets.App, app.Key, null,
                Summary: JsonSerializer.Serialize(new { part = k + 1, parts = chunks.Count, items = chunks[k] })));
        return chunks.Count;
    }

    /// <summary>
    /// 一項明細：先遮蔽（同 AuditSummary）；單項本身就超過一筆的上限時（例如很大的規則組），舊值與新值改記長度與雜湊、標 truncated，
    /// 不讓分出來的那筆超過欄位上限（審查 S1）。
    /// </summary>
    private static JsonObject Fit(JsonObject entry, int budget)
    {
        AuditSummary.Mask(entry);
        if (entry.ToJsonString().Length <= budget) return entry;
        foreach (var key in new[] { "old", "new" })
            if (entry[key] is { } value)
            {
                var text = value.ToJsonString();
                entry[key] = new JsonObject
                {
                    ["length"] = text.Length,
                    ["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))
                };
            }
        entry["truncated"] = true;
        return entry;
    }
}
