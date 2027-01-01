using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.AppService.Commands;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.DashboardService.Commands.AdminCreateDashboard;
using DynamicModules.Application.Dynamic.DashboardService.Commands.AdminSetDashboardAssignments;
using DynamicModules.Application.Dynamic.DashboardService.Data;
using DynamicModules.Application.Dynamic.ReportService.Commands.CreateReport;
using DynamicModules.Application.Dynamic.ReportService.Commands.SetReportShares;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>
/// 建 Demo 的結構（一律以 admin）：依 <see cref="DemoCatalog.AppIds"/> 開啟內建應用程式（群組對應到 Demo 的既有群組），
/// 再建示範報表與預設儀表板。呼叫端要在交易內；任何一步失敗就回 Failed（訊息前面加步驟名），由外層回滾。
/// </summary>
public sealed class DemoStructure(
    ISender sender, IPermissionRepository permissions, AppOpener appOpener, IAppRepository apps, IReportRepository reports, IModuleRepository modules,
    EventService.EffectBudget budget, IWriteJournal journal, AppService.SharedMasters.MasterSymbols masterSymbols,
    ApprovalService.ApprovalWriteContext approvalContext, ApprovalService.ApprovalLockService approvalLock,
    AttachmentService.AttachmentUploadTracker uploadTracker, TaskService.TaskVisibilityService taskVisibility,
    ReportService.TaskReportSource taskReports, AppService.AppCatalog catalog, IUnitOfWork uow, WriteAcknowledgement acknowledgement)
{
    public const string CrmAppId = DemoCatalog.CrmAppId;

    /// <summary>把「每個 HTTP 請求一份」的 scoped 狀態歸零；產生器每一步與測試的每次請求共用這一份清單。</summary>
    public static void ResetPerRequestState(IWriteJournal journal, EventService.EffectBudget budget,
        ApprovalService.ApprovalWriteContext approvalContext, ApprovalService.ApprovalLockService approvalLock,
        AttachmentService.AttachmentUploadTracker uploadTracker, TaskService.TaskVisibilityService taskVisibility,
        ReportService.TaskReportSource taskReports)
    {
        journal.Clear();
        budget.Reset();
        approvalContext.Clear();
        approvalLock.Reset();
        uploadTracker.Forget();
        taskVisibility.Reset();
        taskReports.Reset();
    }

    /// <summary>
    /// <see cref="BuildAsync"/> 回報幾次：共用主檔往來對象、每個應用程式、權限與整合欄位的調整、每張報表、每張儀表板各一次。
    /// </summary>
    public static int StepCount => 1 + DemoCatalog.AppIds.Count + 1 + DemoReports.All.Count + DemoDashboards.All.Count;

    /// <param name="stepDone">每完成一步呼叫一次，成功時共 <see cref="StepCount"/> 次（產生進度用）。</param>
    public async Task<(DemoContext? Context, ServiceResult? Failed)> BuildAsync(DateOnly today, CancellationToken ct, Action? stepDone = null)
    {
        using var _ = ActingScope.Begin("admin");
        var groupIds = (await permissions.ListGroupsAsync(ct)).ToDictionary(g => g.Key, g => g.Id);

        // 套件的群組代號 → Demo 既有的群組，所以示範帳號一登入就有權限走完整條流程。
        // 共用主檔隨使用它的應用程式自動開啟，主檔的管理員群組對應到 MIS
        var masterMap = new Dictionary<string, Dictionary<string, GroupMapEntry>>
        {
            ["partner"] = new() { ["steward"] = new GroupMapEntry("map", groupIds["mis"]) },
            ["contact"] = new() { ["steward"] = new GroupMapEntry("map", groupIds["mis"]) },
            ["item"] = new() { ["steward"] = new GroupMapEntry("map", groupIds["mis"]) },
            [DemoCatalog.AddressMasterId] = new() { ["steward"] = new GroupMapEntry("map", groupIds["mis"]) },
            [DemoCatalog.EquipmentMasterId] = new() { ["steward"] = new GroupMapEntry("map", groupIds["mis"]) }
        };
        // 往來對象先以推導舊版開啟，之後的應用程式直接綁定它，更新頁才有主檔段可示範（§9.6.5 pkg1d2）
        var partner = await appOpener.OpenTextAsync(DemoOldCrm.DerivePartner(catalog.OriginalOf(DemoOldCrm.PartnerId)!),
            new OpenAppBody(null, null, masterMap[DemoOldCrm.PartnerId], null, masterMap), ct, asMaster: true);
        if (!partner.Result.IsSuccess) return (null, Fail($"開啟共用主檔 {DemoOldCrm.PartnerId}", partner.Result));
        stepDone?.Invoke();
        var opened = new Dictionary<string, TemplateIdMap>();
        foreach (var (appId, map) in new (string, (string Code, string Group)[])[]
        {
            (DemoCatalog.CrmAppId, [("sales", "sales"), ("manager", "sales-manager")]),
            // 銷售查詢對到倉管：倉管從訂單轉出貨要讀得到訂單（含單價）；生管讀訂單改由 AdjustSalesOrderPermissionsAsync 補唯讀列
            (DemoCatalog.SalesAppId, [("sales", "sales"), ("manager", "sales-manager"), ("viewer", "warehouse")]),
            // 生產查詢對到業務：訂單頁看工令進度；業務主管另由 AdjustProductionPermissionsAsync 補唯讀列（pb4 D-12a）
            (DemoCatalog.ProductionAppId, [("viewer", "sales"), ("floor", "floor"), ("qa", "qa"), ("planner", "planner")]),
            // 採購查詢對到倉管：倉管從採購單轉進貨要讀得到採購單（含單價）
            // 請購人員對到生管組（s4p1）：生管開請購單、範圍本人
            (DemoCatalog.PurchaseAppId, [("requester", "planner"), ("buyer", "purchasing"), ("manager", "ops-manager"), ("viewer", "warehouse")]),
            (DemoCatalog.InventoryAppId, [("buyer", "purchasing"), ("keeper", "warehouse"), ("manager", "ops-manager"), ("viewer", "inv-viewer")]),
            (DemoCatalog.MaintenanceAppId, [("maint", "maint"), ("floor", "floor")]),
            (DemoCatalog.QualityAppId, [("qa", "qa"), ("reporter", "floor"), ("viewer", "planner")]),
            (DemoCatalog.DesignCaseAppId, [("sales", "sales"), ("manager", "sales-manager"), ("designer", "design")]),
            (DemoCatalog.EventRegistrationAppId, [("events", "sales")]),
            // 會計（s3c2）：示範公司沒有專職會計，採購人員兼記帳、營運主管當會計主管（也能勾對帳）、MIS 掛出納、業務主管看報表；
            // 同一個 Demo 群組不能對到兩個套件群組，出納才另掛 MIS
            (DemoCatalog.AccountingAppId, [("clerk", "purchasing"), ("cashier", "mis"), ("manager", "ops-manager"), ("viewer", "sales-manager")])
        })
        {
            var groupMap = map.ToDictionary(m => m.Code, m => new GroupMapEntry("map", groupIds[m.Group]));
            var body = new OpenAppBody(null, null, groupMap, null, masterMap);
            // 前一個應用程式已整個存好，它追蹤的實體用不到了：放掉，免得每次存檔的變更偵測越掃越多（pf1 §8，同 #200 的 BeginStep）。
            // 這段只用 Id，不改先前拿到的實體；有未存的修改就不放
            uow.DiscardIfSaved();
            // 客戶開發、銷售、採購開推導出的舊版，示範升級預覽（套件更新設計 §11.1）；其他照目錄版開啟，自己已是最新
            var app = appId switch
            {
                DemoCatalog.CrmAppId => await appOpener.OpenTextAsync(DemoOldCrm.Derive(catalog.OriginalOf(appId)!), body, ct, releaseOpenedMasters: true),
                DemoCatalog.SalesAppId => await appOpener.OpenTextAsync(DemoOldCrm.DeriveSales(catalog.OriginalOf(appId)!), body, ct, releaseOpenedMasters: true),
                DemoCatalog.PurchaseAppId => await appOpener.OpenTextAsync(DemoOldCrm.DerivePurchase(catalog.OriginalOf(appId)!), body, ct, releaseOpenedMasters: true),
                _ => await appOpener.OpenAsync(appId, body, ct, releaseOpenedMasters: true)
            };
            if (!app.Result.IsSuccess) return (null, Fail($"開啟積木包 {appId}", app.Result));
            opened[appId] = app.Ids!;
            stepDone?.Invoke();
        }
        if (await AdjustSalesOrderPermissionsAsync(opened[DemoCatalog.SalesAppId], groupIds, ct) is { } grantFailed)
            return (null, Fail("調整銷售訂單的權限", grantFailed));
        if (await AdjustProductionPermissionsAsync(opened[DemoCatalog.ProductionAppId], groupIds, ct) is { } productionFailed)
            return (null, Fail("調整生產的權限", productionFailed));
        if (await GrantPlanningToManagerAsync(opened, groupIds, ct) is { } planningFailed)
            return (null, Fail("給營運主管執行 MRP 的權限", planningFailed));
        if (await ShareProductionReportsAsync(groupIds, ct) is { } shareFailed)
            return (null, Fail("分享生產的工令報表", shareFailed));

        opened[DemoCatalog.ProductionAppId] = await WithIntegrationFieldsAsync(DemoCatalog.ProductionAppId, opened[DemoCatalog.ProductionAppId], ct);
        opened[DemoCatalog.QualityAppId] = await WithIntegrationFieldsAsync(DemoCatalog.QualityAppId, opened[DemoCatalog.QualityAppId], ct);
        opened[DemoCatalog.InventoryAppId] = await WithIntegrationFieldsAsync(DemoCatalog.InventoryAppId, opened[DemoCatalog.InventoryAppId], ct);
        // 銷售訂單的出貨倉（s2g4 預留示範指定台中倉）是銷售對庫存整合的欄位
        opened[DemoCatalog.SalesAppId] = await WithIntegrationFieldsAsync(DemoCatalog.SalesAppId, opened[DemoCatalog.SalesAppId], ct);
        // 會計的銷項發票挑出貨明細、折讓挑發票明細是會計對銷售、庫存整合的欄位（s3c4）
        opened[DemoCatalog.AccountingAppId] = await WithIntegrationFieldsAsync(DemoCatalog.AccountingAppId, opened[DemoCatalog.AccountingAppId], ct);
        stepDone?.Invoke();
        var ids = opened[DemoCatalog.ProductionAppId];
        var (reportIds, reportFailure) = await CreateReportsAsync(opened, groupIds, stepDone, ct);
        if (reportFailure is not null) return (null, reportFailure);
        foreach (var appId in opened.Keys)
            foreach (var report in (await apps.GetByKeyAsync(appId, ct))!.Reports)
                reportIds[(await reports.GetAsync(report.ReportId, ct))!.NameI18n.Resolve(I18nText.FallbackLocale)] = report.ReportId;

        var failed = await CreateDashboardsAsync(reportIds, groupIds, stepDone, ct);
        if (failed is not null) return (null, failed);

        var masters = await MastersAsync(ct);
        void BeginRequest()
        {
            ResetPerRequestState(journal, budget, approvalContext, approvalLock, uploadTracker, taskVisibility, taskReports);
            // 每步各自存檔，上一步追蹤的實體用不到了；累積下來每次 SaveChanges 都要掃一遍，產生時間約三倍（#200）
            uow.Discard();
        }
        // 步驟 lambda 內的每個請求送出前也歸零，同一步連送「建立」再「過帳」才不會被日誌合併（#257）
        var demoSender = new DemoSender(sender, BeginRequest);
        return (new DemoContext(today, demoSender, ids, groupIds)
        {
            BeginStep = BeginRequest,
            Acknowledgement = acknowledgement,
            Crm = new DemoContext(today, demoSender, opened[DemoCatalog.CrmAppId], groupIds),
            Sales = new DemoContext(today, demoSender, opened[DemoCatalog.SalesAppId], groupIds),
            Purchase = new DemoContext(today, demoSender, opened[DemoCatalog.PurchaseAppId], groupIds),
            Inventory = new DemoContext(today, demoSender, opened[DemoCatalog.InventoryAppId], groupIds),
            Maintenance = new DemoContext(today, demoSender, opened[DemoCatalog.MaintenanceAppId], groupIds),
            Quality = new DemoContext(today, demoSender, opened[DemoCatalog.QualityAppId], groupIds),
            DesignCase = new DemoContext(today, demoSender, opened[DemoCatalog.DesignCaseAppId], groupIds),
            EventRegistration = new DemoContext(today, demoSender, opened[DemoCatalog.EventRegistrationAppId], groupIds),
            Accounting = new DemoContext(today, demoSender, opened[DemoCatalog.AccountingAppId], groupIds),
            Masters = masters is null ? null : new DemoContext(today, demoSender, masters, groupIds)
        }, null);
    }

    /// <summary>
    /// 情境跑完後以「客戶」身分改客戶開發（套件更新設計 §11.1）：主旨的繁中標籤改成第三個值（兩邊都改）、停用活動的「說明」（只有客戶改）、
    /// 刪掉活動的「地點」（客戶已刪除；情境不填它，沒有資料才能刪）、在潛在客戶加一個自己的欄位（客戶新增）。排在情境之後，情境寫值不受影響。
    /// </summary>
    public async Task<ServiceResult?> CustomizeCrmAsync(TemplateIdMap crm, CancellationToken ct)
    {
        using var _ = ActingScope.Begin("admin");
        async Task<Domain.Entities.Dynamic.Field> FieldAsync(string name)
        {
            var module = (await modules.GetByKeyAsync(crm.ModuleKeys[name[..name.IndexOf('.')]], includeChildren: true, ct))!;
            return module.Blocks.SelectMany(b => b.Fields).First(f => f.Id == crm.FieldIds[name]);
        }
        var subject = await FieldAsync("activity.subject");
        var label = new Domain.ValueObjects.I18nText(subject.LabelI18n.Values);
        label.Set("zh-TW", DemoOldCrm.CustomerSubject);
        var steps = new List<(string Step, Func<Task<ServiceResult>> Run)>
        {
            ("改主旨標籤", async () => await sender.Send(new FieldService.Commands.UpdateField.UpdateFieldRequest(subject.Id, subject.Type, label, subject.Config, subject.BlockId), ct)),
            ("停用活動說明", async () => await sender.Send(new FieldService.Commands.SetFieldStatus.SetFieldStatusRequest(crm.FieldIds["campaign.note"], Domain.Entities.Dynamic.FieldStatus.Inactive), ct)),
            ("刪除活動地點", async () => await DeleteFieldAsync(crm.FieldIds["campaign.location"])),
            ("潛在客戶加欄位", async () => await sender.Send(new FieldService.Commands.AddField.AddFieldRequest(crm.ModuleKeys["lead"],
                (await FieldAsync("lead.company")).BlockId, Domain.Entities.Dynamic.FieldType.Text,
                new Domain.ValueObjects.I18nText([KeyValuePair.Create("zh-TW", "產業別")]), new Domain.ValueObjects.FieldConfig(), Designer: true), ct))
        };
        foreach (var (step, run) in steps)
            if (await run() is { IsSuccess: false } failed) return Fail($"客戶修改客戶開發：{step}", failed);
        return null;

        async Task<ServiceResult> DeleteFieldAsync(long id)
        {
            // 刪除要先停用，清除的筆數要對上預檢的數字
            var off = await sender.Send(new FieldService.Commands.SetFieldStatus.SetFieldStatusRequest(id, Domain.Entities.Dynamic.FieldStatus.Inactive), ct);
            if (!off.IsSuccess) return off;
            var first = await sender.Send(new DeleteService.Commands.DeleteField.DeleteFieldRequest(id, 0), ct);
            if (first is { IsConflict: true, Data: DeleteService.Data.DeleteCheckResponse { CanDelete: false } blocked })
                return ServiceResult.Conflict(string.Join("、", blocked.Blockers.Select(b => $"{b.Kind}:{b.Name}")));
            return first is { IsConflict: true, Data: DeleteService.Data.DeleteCheckResponse check }
                ? await sender.Send(new DeleteService.Commands.DeleteField.DeleteFieldRequest(id, check.Purge.Records), ct) : first;
        }
    }

    /// <summary>
    /// 銷售訂單開啟後以「客戶」身分補權限（明細跟隨表頭）：品保、現場開品質異常要選訂單（品質管理對銷售的整合欄位，整合不代授權限），
    /// 生管開工令要選來源訂單：替 Demo 的 qa、floor、planner 群組各補一列唯讀權限（不看價）。
    /// 業務群組的「本人」範圍由積木包出廠（hr1b 起依客戶負責人，HRM 設計 §8.5），不再在這裡覆寫。
    /// 模組權限存檔是整份取代，先讀出現有的群組列、欄位權限與選項範圍再合併送出，不蓋掉開啟時建的業務、主管、查詢三列。
    /// qa、floor、planner 三個群組的列例外：整列換成唯讀列，不和原有的列合併（積木包目前沒有給這三組訂單權限；之後給了要改成合併）。
    /// </summary>
    private async Task<ServiceResult?> AdjustSalesOrderPermissionsAsync(TemplateIdMap sales, IReadOnlyDictionary<string, long> groupIds, CancellationToken ct)
    {
        var key = sales.ModuleKeys["order"];
        var read = await sender.Send(new PermissionService.Queries.GetModulePermissions.GetModulePermissionsRequest(key), ct);
        if (!read.IsSuccess) return read;
        var current = (PermissionService.Data.ModulePermissionsResponse)read.Data!;
        var added = new[] { "qa", "floor", "planner" }.Select(g => groupIds[g]).ToHashSet();
        var readOnly = new PermissionService.Data.PrivilegesDto(true, false, false, false, false, false, false);
        var groups = current.Groups.Where(g => !added.Contains(g.GroupId))
            .Concat(added.Select(id => new PermissionService.Data.GroupPermissionDto(id, readOnly, Domain.Entities.Dynamic.DataScope.All))).ToList();
        var saved = await sender.Send(new PermissionService.Commands.SaveModulePermissions.SaveModulePermissionsRequest(key,
            new PermissionService.Data.ModulePermissionsDto(groups, current.Users, current.Fields, current.Options)), ct);
        return saved.IsSuccess ? null : saved;
    }

    /// <summary>
    /// 生產開啟後以「客戶」身分替 Demo 的業務主管群組 sales-manager 補工令、報工、製程各一列唯讀（全部範圍）：
    /// 生產查詢只對到業務群組，業務主管 manager01 只屬 sales-manager，補上後業務與業務主管看到的工令進度不變（pb4 D-12a）。
    /// 倉管群組 warehouse 另補工令一列唯讀：領退料單要選得到工令（整合不代授權限，s2g3）。
    /// 模組權限存檔是整份取代，照 <see cref="AdjustSalesOrderPermissionsAsync"/> 先讀出現有列再合併，不蓋掉開啟時建的列。
    /// </summary>
    private async Task<ServiceResult?> AdjustProductionPermissionsAsync(TemplateIdMap production, IReadOnlyDictionary<string, long> groupIds, CancellationToken ct)
    {
        var readOnly = new PermissionService.Data.PrivilegesDto(true, false, false, false, false, false, false);
        foreach (var code in new[] { "workorder", "report", "process" })
        {
            var key = production.ModuleKeys[code];
            var read = await sender.Send(new PermissionService.Queries.GetModulePermissions.GetModulePermissionsRequest(key), ct);
            if (!read.IsSuccess) return read;
            var current = (PermissionService.Data.ModulePermissionsResponse)read.Data!;
            var added = (code == "workorder" ? new[] { "sales-manager", "warehouse" } : ["sales-manager"]).Select(g => groupIds[g]).ToHashSet();
            var groups = current.Groups.Where(g => !added.Contains(g.GroupId))
                .Concat(added.Select(id => new PermissionService.Data.GroupPermissionDto(id, readOnly, Domain.Entities.Dynamic.DataScope.All))).ToList();
            var saved = await sender.Send(new PermissionService.Commands.SaveModulePermissions.SaveModulePermissionsRequest(key,
                new PermissionService.Data.ModulePermissionsDto(groups, current.Users, current.Fields, current.Options)), ct);
            if (!saved.IsSuccess) return saved;
        }
        return null;
    }

    /// <summary>
    /// 營運主管群組 ops-manager 補執行 MRP 要的權限（s4p5 設計 §16）：採購與庫存的主管本來就讀得到請購、採購單與庫存異動，
    /// 另補訂單、物料表、報工唯讀（工令的未完工量由報工彙總而來），工令與 MRP 執行可新增。生管組維持不能執行，示範「缺哪些權限一次列出」。
    /// </summary>
    private async Task<ServiceResult?> GrantPlanningToManagerAsync(IReadOnlyDictionary<string, TemplateIdMap> opened, IReadOnlyDictionary<string, long> groupIds, CancellationToken ct)
    {
        var (production, manager) = (opened[DemoCatalog.ProductionAppId], groupIds["ops-manager"]);
        foreach (var (key, add) in new[]
                 {
                     (opened[DemoCatalog.SalesAppId].ModuleKeys["order"], false), (production.ModuleKeys["bom"], false), (production.ModuleKeys["report"], false),
                     (production.ModuleKeys["workorder"], true), (production.ModuleKeys["mrp-run"], true)
                 })
        {
            var read = await sender.Send(new PermissionService.Queries.GetModulePermissions.GetModulePermissionsRequest(key), ct);
            if (!read.IsSuccess) return read;
            var current = (PermissionService.Data.ModulePermissionsResponse)read.Data!;
            var row = new PermissionService.Data.GroupPermissionDto(manager, new PermissionService.Data.PrivilegesDto(true, add, add, false, false, false, false), Domain.Entities.Dynamic.DataScope.All);
            var saved = await sender.Send(new PermissionService.Commands.SaveModulePermissions.SaveModulePermissionsRequest(key,
                new PermissionService.Data.ModulePermissionsDto([.. current.Groups.Where(g => g.GroupId != manager), row], current.Users, current.Fields, current.Options)), ct);
            if (!saved.IsSuccess) return saved;
        }
        return null;
    }

    /// <summary>
    /// 生產的工令報表隨「生產查詢」分享給業務群組；業務主管不在生產查詢，以「客戶」身分把這兩張也分享給 sales-manager（pb4 D-12a）。
    /// 報表分享是整份取代，先讀出現有群組再合併。
    /// </summary>
    private async Task<ServiceResult?> ShareProductionReportsAsync(IReadOnlyDictionary<string, long> groupIds, CancellationToken ct)
    {
        var production = (await apps.GetByKeyAsync(DemoCatalog.ProductionAppId, ct))!;
        foreach (var link in production.Reports.Where(r => r.Code is "mesWoStatus" or "mesOverdueWo"))
        {
            var report = (await reports.GetAsync(link.ReportId, ct))!;
            var saved = await sender.Send(new SetReportSharesRequest(report.Id,
                [.. report.Shares.Select(s => s.GroupId), groupIds["sales-manager"]]), ct);
            if (!saved.IsSuccess) return saved;
        }
        return null;
    }

    /// <summary>已開啟主檔的符號對照（&lt;主檔 id&gt;/&lt;模組&gt;.&lt;欄位&gt;），給 <see cref="Scenarios.MasterScenario"/> 用；沒有主檔時是 null。</summary>
    private async Task<TemplateIdMap?> MastersAsync(CancellationToken ct)
    {
        var masters = new List<Domain.Entities.Dynamic.App>();
        foreach (var id in new[] { "partner", "contact", "item", "tax", "currency", DemoCatalog.AddressMasterId, DemoCatalog.EquipmentMasterId })
            if (await apps.GetByKeyAsync(id, ct) is { } master) masters.Add(master);
        if (masters.Count == 0) return null;
        var seeds = await masterSymbols.SeedsAsync(masters, ct);
        return new TemplateIdMap(seeds.Fields, seeds.FieldKeys, seeds.Options, new Dictionary<string, long>(),
            seeds.Modules.ToDictionary(m => m.Key, m => m.Value.Key));
    }

    /// <summary>
    /// 整合欄位不在套件的 id 對照裡（夥伴應用程式開啟後才建），所以從整合的登記取欄位 id，補進 FieldKeys，
    /// 讓情境可以用 ctx.Values("workorder", ("order", ...)) 一樣的寫法填值（生產的工令來源訂單；品質管理的品質異常工令、訂單）。
    /// </summary>
    private async Task<TemplateIdMap> WithIntegrationFieldsAsync(string appId, TemplateIdMap ids, CancellationToken ct)
    {
        var app = (await apps.GetByKeyAsync(appId, ct))!;
        var items = (await apps.ListIntegrationsAsync(ct)).Where(r => r.AppId == app.Id)
            .SelectMany(r => (AppService.Integrations.IntegrationRegistry.Items(r)
                ?? throw new InvalidOperationException($"示範資料：{appId} 的整合 {r.Code} 登記讀不出來")).Fields).ToList();
        var keys = ids.FieldKeys.ToDictionary(x => x.Key, x => x.Value);
        foreach (var item in items)
        {
            var module = await modules.GetByKeyAsync(ids.ModuleKeys[item.Module], true, ct);
            var field = module?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == item.FieldId);
            if (field is not null) keys[$"{item.Module}.{item.Code}"] = field.Key;
        }
        return ids with { FieldKeys = keys };
    }

    /// <summary>建示範報表並分享給各情境的主管群組（擁有者是 admin）。回報表名稱對應的 id，儀表板卡片用。</summary>
    private async Task<(Dictionary<string, long> Ids, ServiceResult? Failed)> CreateReportsAsync(
        IReadOnlyDictionary<string, TemplateIdMap> opened, IReadOnlyDictionary<string, long> groupIds, Action? stepDone, CancellationToken ct)
    {
        var reportIds = new Dictionary<string, long>();
        foreach (var spec in DemoReports.All)
        {
            var name = spec.Name.Resolve(I18nText.FallbackLocale);
            var step = $"建報表 {name}";
            var created = await sender.Send(new CreateReportRequest(spec.Name, spec.Build(opened[spec.AppId])), ct);
            if (!created.IsSuccess) return (reportIds, Fail(step, created));
            var id = ((ReportDetail)created.Data!).Id;
            var shared = await sender.Send(new SetReportSharesRequest(id, [.. spec.GroupKeys.Select(k => groupIds[k])]), ct);
            if (!shared.IsSuccess) return (reportIds, Fail(step, shared));
            reportIds[name] = id;
            stepDone?.Invoke();
        }
        return (reportIds, null);
    }

    /// <summary>建預設的指派版儀表板並指派給群組（依 <see cref="DemoDashboards.All"/> 的順序）。</summary>
    private async Task<ServiceResult?> CreateDashboardsAsync(
        IReadOnlyDictionary<string, long> reportIds, IReadOnlyDictionary<string, long> groupIds, Action? stepDone, CancellationToken ct)
    {
        var builtIns = (await reports.ListBuiltInAsync(ct)).ToDictionary(r => r.BuiltInCode!, r => r.Id);
        foreach (var spec in DemoDashboards.All)
        {
            var step = $"建儀表板 {spec.Name.Resolve(I18nText.FallbackLocale)}";
            // 內建報表由啟動同步建立；缺了就是啟動流程沒跑，停下而不是放一張斷掉的卡片
            if (spec.Cards.FirstOrDefault(c => c.BuiltInCode is { } code && !builtIns.ContainsKey(code)) is { } missing)
                return ServiceResult.Invalid(new Dictionary<string, string[]> { ["dashboard"] = [$"{step}：找不到內建報表 {missing.BuiltInCode}"] });
            var layout = new DashboardLayout([.. spec.Cards.Select((c, i) =>
                new DashboardCard($"c{i + 1}", c.BuiltInCode is { } code ? builtIns[code] : reportIds[c.ReportName], c.Title, c.Viz, c.X, c.Y, c.W, c.H, c.Options))]);
            var created = await sender.Send(new AdminCreateDashboardRequest(spec.Name, layout), ct);
            if (!created.IsSuccess) return Fail(step, created);
            var assigned = await sender.Send(
                new AdminSetDashboardAssignmentsRequest(((AdminDashboardDetail)created.Data!).Id, [.. spec.GroupKeys.Select(k => groupIds[k])]), ct);
            if (!assigned.IsSuccess) return Fail(step, assigned);
            stepDone?.Invoke();
        }
        return null;
    }

    /// <summary>失敗結果的訊息前面加步驟名：404／409 改 Message，400 改每則錯誤訊息；403 原樣。</summary>
    private static ServiceResult Fail(string step, ServiceResult r)
    {
        if (r.IsForbidden) return r;
        var message = $"{step}：{r.Message}";
        if (r.IsNotFound) return ServiceResult.NotFound(message);
        if (r.IsConflict) return r.Data is null ? ServiceResult.Conflict(message) : ServiceResult.ConflictWith(message, r.Data);
        return ServiceResult.Invalid(r.Errors.ToDictionary(e => e.Key, e => e.Value.Select(v => $"{step}：{v}").ToArray()));
    }
}
