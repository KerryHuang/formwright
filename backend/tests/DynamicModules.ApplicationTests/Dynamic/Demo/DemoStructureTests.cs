using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Commands;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Queries;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.DemoService.Commands.GenerateDemoData;
using DynamicModules.Application.Dynamic.ModuleService.Commands.CreateModule;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Queries.GetModule;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Application.Dynamic.ReportService.Queries.GetReports;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.PermissionService.Queries.GetModulePermissions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>產生後的結構用共用的產生結果；衝突與「產生前」的檢查各自建新庫（不產生）。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class DemoStructureTests(DemoGeneratedFixture fx)
{
    private static I18nText Text(string zh) => new([KeyValuePair.Create("zh-TW", zh)]);

    private Task<ModuleDetailResponse> Module(string key) => fx.Module(key);

    private async Task<ModulePermissionsResponse> Permissions(string key) =>
        (ModulePermissionsResponse)(await fx.Host.Send(new GetModulePermissionsRequest(key))).Data!;

    private async Task<Dictionary<string, long>> GroupIds() =>
        await fx.Host.Db.Context.Set<PermissionGroup>().AsNoTracking().ToDictionaryAsync(g => g.Key, g => g.Id);

    private static FieldResponse Field(ModuleDetailResponse m, string label) =>
        m.Blocks.SelectMany(b => b.Fields).Single(f => f.Label.Resolve("zh-TW") == label);

    [Fact]
    public async Task Generate_BuildsAllModulesActive()
    {
        fx.Generated();

        var apps = fx.Host.Services.GetRequiredService<AppCatalog>();
        foreach (var id in DemoCatalog.AppIds)
            foreach (var module in apps.BuiltIns.Single(p => p.Manifest.Id == id).Modules)
                (await Module(module.Key)).Status.Should().Be("Active", module.Key);
        // pb2：銷售訂單不再有品質異常筆數彙總；工令參照銷售訂單是生產 fromSales 整合的欄位。
        // pb4：品質異常的訂單、工令是品質管理 fromSales、fromProduction 整合的欄位
        foreach (var (module, label, target) in new[]
                 { ("prod-workorder", "來源訂單", "sales-order"), ("quality-issue", "訂單", "sales-order"), ("quality-issue", "工令", "prod-workorder") })
        {
            var field = Field(await Module(module), label);
            field.Type.Should().Be(FieldType.Reference, module);
            field.Config.RefTarget!.Key.Should().Be(target, $"{module}.{label}");
        }
    }

    [Fact]
    public async Task Generate_OpensQuality_WithItsGroupsMappedToTheDemoGroups()
    {
        fx.Generated();

        var db = fx.Host.Db.Context;
        var app = await db.Set<App>().AsNoTracking().SingleAsync(a => a.Key == DemoCatalog.QualityAppId);
        app.Kind.Should().Be(AppKind.App);
        // pb4 D-16：排在生產、銷售之後（兩個整合開啟時就 Active）、設備保養之後
        DemoCatalog.AppIds.Should().ContainInOrder(DemoCatalog.CrmAppId, DemoCatalog.SalesAppId, DemoCatalog.ProductionAppId, DemoCatalog.InventoryAppId,
            DemoCatalog.MaintenanceAppId, DemoCatalog.QualityAppId, DemoCatalog.DesignCaseAppId, DemoCatalog.EventRegistrationAppId);
        var groups = await GroupIds();
        foreach (var key in new[] { "quality-issue", "quality-insp-item", "quality-insp" })
            (await Permissions(key)).Groups.Single(g => g.GroupId == groups["qa"]).Privileges.Delete.Should().BeTrue($"{key}：品質管理人員 qa 對到 Demo 的 qa");
        var issue = await Permissions("quality-issue");
        issue.Groups.Single(g => g.GroupId == groups["floor"]).Should().Be(
            new GroupPermissionDto(groups["floor"], new PrivilegesDto(true, true, false, false, false, false, false), DataScope.Group), "回報 reporter 對到 Demo 的 floor");
        issue.Groups.Single(g => g.GroupId == groups["planner"]).Privileges.Should().Be(
            new PrivilegesDto(true, false, false, false, false, false, false), "查詢 viewer 對到 Demo 的 planner");
        (await Permissions("quality-insp")).Groups.Single(g => g.GroupId == groups["floor"]).Privileges.IsEmpty.Should().BeTrue("回報群組沒有檢驗權限");
    }

    [Fact]
    public async Task Generate_OpensTheEventRegistrationTemplate_WithItsGroupMappedToTheDemoSalesGroup()
    {
        fx.Generated();

        var db = fx.Host.Db.Context;
        var app = await db.Set<App>().AsNoTracking().SingleAsync(a => a.Key == DemoCatalog.EventRegistrationAppId);
        app.Kind.Should().Be(AppKind.Template);
        DemoCatalog.AppIds.Should().ContainInOrder(DemoCatalog.DesignCaseAppId, DemoCatalog.EventRegistrationAppId, DemoCatalog.AccountingAppId);
        DemoCatalog.AppIds[^2].Should().Be(DemoCatalog.EventRegistrationAppId, "排在設計案之後、會計之前");
        var groups = await GroupIds();
        (await Permissions("ev-event")).Groups.Single(g => g.GroupId == groups["sales"]).Privileges.Add.Should().BeTrue("套件的 events 群組對應到 Demo 的 sales（明細沿用表頭權限）");
        (await db.Set<AppBaseline>().AsNoTracking().AnyAsync(x => x.AppId == app.Id)).Should().BeFalse("範本開啟後屬於客戶，不留升級基準");
    }

    [Fact]
    public async Task Generate_WritesABaseline_ForEveryOpenedApp_IncludingAutoOpenedMasters()
    {
        fx.Generated();

        // 套件更新設計 §5.4、U21：Demo 產生器經 AppOpener 開啟，基準不必另寫；客戶開發、銷售、採購與往來對象開的是推導的舊版，基準是推導文字，其他是目錄原文
        var catalog = fx.Host.Services.GetRequiredService<AppCatalog>();
        var db = fx.Host.Db.Context;
        var apps = await db.Set<App>().AsNoTracking().ToListAsync();
        var baselines = await db.Set<AppBaseline>().AsNoTracking().ToDictionaryAsync(b => b.AppId);
        apps.Select(a => a.Key).Should().Contain(DemoCatalog.AppIds).And.Contain(["partner", "contact"]);
        foreach (var app in apps.Where(a => a.Kind != AppKind.Template)) // 範本開啟後屬於客戶，不留基準
            baselines.Should().ContainKey(app.Id, app.Key).WhoseValue.PackageJson.Should().Be(
                app.Key == DemoCatalog.CrmAppId ? DemoOldCrm.Derive(catalog.OriginalOf(app.Key)!)
                : app.Key == DemoCatalog.SalesAppId ? DemoOldCrm.DeriveSales(catalog.OriginalOf(app.Key)!)
                : app.Key == DemoCatalog.PurchaseAppId ? DemoOldCrm.DerivePurchase(catalog.OriginalOf(app.Key)!)
                : app.Key == DemoOldCrm.PartnerId ? DemoOldCrm.DerivePartner(catalog.OriginalOf(app.Key)!) : catalog.OriginalOf(app.Key), app.Key);
        foreach (var key in new[] { DemoCatalog.CrmAppId, DemoCatalog.SalesAppId, DemoCatalog.PurchaseAppId, DemoOldCrm.PartnerId })
            apps.Single(a => a.Key == key).PackageVersion.Should().Be(DemoOldCrm.Older(catalog.BuiltIns.Single(p => p.Manifest.Id == key).Manifest.Version), key);
    }

    /// <summary>
    /// U21 與 §11.2 pkg1b、pkg1d2 的示範路徑：CRM 有新版，預覽列出各分類與往來對象的主檔段；銷售有新版，可勾的只有列印範本「報價單」（pb2 從客戶開發搬過來），另列出 Demo 改過的業務訂單範圍（只有客戶改）；
    /// 庫存自己已是最新、只有主檔段。
    /// </summary>
    [Fact]
    public async Task Generate_CrmPreview_ShowsEveryDemoCategory_AndInventoryOnlyHasTheMaster()
    {
        fx.Generated();

        var preview = (UpgradePreview)(await fx.Host.Send(new PreviewAppUpgradeRequest(DemoCatalog.CrmAppId, new UpgradeBody(null, null)))).Data!;
        UpgradeItemResponse Item(string id) => preview.Items.Should().ContainSingle(i => i.Id == id, id).Subject;
        preview.HasBaseline.Should().BeTrue();
        Item($"option:{DemoOldCrm.RemovedOption}").Should().Match<UpgradeItemResponse>(i => i.Category == "added" && i.DefaultSelected, "推導時拿掉的是新版新增，不是客戶已刪除");
        Item("field:lead.company").Should().Match<UpgradeItemResponse>(i => i.Category == "newOnly" && i.DefaultSelected
            && i.Properties.Single().Locale == "th");
        var subject = Item("field:activity.subject");
        subject.Category.Should().Be("both");
        subject.DefaultSelected.Should().BeFalse();
        subject.Properties.Single().Should().Match<UpgradeProperty>(p => p.Base!.ToString() == DemoOldCrm.OldSubject
            && p.Current!.ToString() == DemoOldCrm.CustomerSubject);
        Item("field:campaign.note").Should().Match<UpgradeItemResponse>(i => i.Category == "customerOnly" && !i.Applicable);
        Item("field:campaign.location").Should().Match<UpgradeItemResponse>(i => i.Category == "customerDeleted" && !i.DefaultSelected);
        preview.Items.Should().NotContain(i => i.Id.Contains("design"), "設計案改成範本，客戶開發的更新沒有它的項目（pb4 D-17）");
        Item($"taskRule:{DemoOldCrm.RenamedTaskRule}").Should().Match<UpgradeItemResponse>(i => i.Category == "newOnly" && i.Applicable && i.DefaultSelected
            && i.Impacts!.Any(x => x.Code == "futureOnly"));
        Item($"field:{DemoOldCrm.PartnerId}/partner.{DemoOldCrm.ContributedField}").Should().Match<UpgradeItemResponse>(i => i.Category == "newOnly"
            && i.Applicable && i.DefaultSelected && i.Properties.Single().Locale == "th", "貢獻的泰文標籤只有新版改（pkg1d2）");
        preview.Blockers.Should().BeEmpty();
        preview.Counts["customerAdded"].Should().Be(1);
        preview.Items.Should().HaveCount(7, "示範之外不能有假差異（列印範本 pb2 搬到銷售，轉移與簽核流程 pb4 搬到採購）");
        ShouldListOnlyThePartnerLabel(preview);

        var sales = (UpgradePreview)(await fx.Host.Send(new PreviewAppUpgradeRequest(DemoCatalog.SalesAppId, new UpgradeBody(null, null)))).Data!;
        sales.Items.Should().HaveCount(2, "示範之外不能有假差異（推導舊版也帶著稅別、幣別貢獻在往來對象上的欄位，不該列出）");
        sales.Items.Should().ContainSingle(i => i.Id == $"printTemplate:{DemoOldCrm.ShortenedTemplate}").Which.Should()
            .Match<UpgradeItemResponse>(i => i.Category == "newOnly" && i.Applicable && i.DefaultSelected, "本文少一行，只有新版改（pkg1d1b）");
        sales.Items.Should().ContainSingle(i => i.Id == "permission:order:2").Which.Should()
            .Match<UpgradeItemResponse>(i => i.Category == "customerOnly" && !i.Applicable, "Demo 把業務的訂單範圍改成本人（D-19）：升級不會蓋掉客戶的設定");
        sales.Blockers.Should().BeEmpty();
        ShouldListOnlyThePartnerLabel(sales);

        var inventory = (UpgradePreview)(await fx.Host.Send(new PreviewAppUpgradeRequest(DemoCatalog.InventoryAppId, new UpgradeBody(null, null)))).Data!;
        inventory.Items.Should().BeEmpty("庫存照目錄版開啟，自己已是最新");
        inventory.FromVersion.Should().Be(inventory.ToVersion);
        inventory.CanApply.Should().BeTrue();
        ShouldListOnlyThePartnerLabel(inventory);

        // 生產照目錄版開啟、自己已是最新；pb4 D-12b 起不依賴往來對象，也沒有主檔新版可列，整個積木包沒有可更新的東西
        var mes = await fx.Host.Send(new PreviewAppUpgradeRequest(DemoCatalog.ProductionAppId, new UpgradeBody(null, null)));
        (mes.IsConflict, mes.Code).Should().Be((true, "upgradeUnavailable"), mes.Message);
    }

    /// <summary>PB4-27 後端：更新頁的「轉移群組只列出」與「簽核中的單照原版本走完」兩項示範在採購單（pb4 D-17）。</summary>
    [Fact]
    public async Task PurchaseOpenedFromDerivedOlder_UpdateShowsTwoItems()
    {
        fx.Generated();

        var preview = (UpgradePreview)(await fx.Host.Send(new PreviewAppUpgradeRequest(DemoCatalog.PurchaseAppId, new UpgradeBody(null, null)))).Data!;
        preview.FromVersion.Should().NotBe(preview.ToVersion, "採購以推導舊版開啟，有新版可更新");
        preview.Items.Select(i => i.Id).Should().BeEquivalentTo(
            ["transition:po:draft>confirmed", "approvalFlow:inv-po-large"], "示範之外不能有假差異（推導舊版也帶著稅別、幣別貢獻在往來對象上的欄位，不該列出）");
        preview.Items.Single(i => i.Id == DemoOldCrm.NarrowedTransition).Should().Match<UpgradeItemResponse>(i => i.Category == "newOnly" && !i.Applicable
            && i.Reason == "transitionGroups", "新版多給主管群組：既有轉移的群組只列出（Q15）");
        var flow = preview.Items.Single(i => i.Id == $"approvalFlow:{DemoOldCrm.RenamedFlow}");
        flow.Should().Match<UpgradeItemResponse>(i => i.Category == "newOnly" && i.Applicable && i.DefaultSelected, "只改關卡名稱，Q27 下仍可勾");
        flow.Impacts.Should().ContainSingle(x => x.Code == "inFlightApprovals" && x.Count == 1, "採購劇本留一張停在總經理關卡的大額單");
        JsonSerializer.Serialize(flow.Properties, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            .Should().Contain(DemoOldCrm.OldStageName, "舊版的關卡叫「總經理核准」");
        preview.Blockers.Should().BeEmpty();
        ShouldListOnlyThePartnerLabel(preview);

        var crm = (UpgradePreview)(await fx.Host.Send(new PreviewAppUpgradeRequest(DemoCatalog.CrmAppId, new UpgradeBody(null, null)))).Data!;
        crm.Items.Should().NotContain(i => i.Id.Contains("design"));
    }

    private static void ShouldListOnlyThePartnerLabel(UpgradePreview preview)
    {
        var partner = preview.Masters.Should().ContainSingle(m => m.Id == DemoOldCrm.PartnerId).Subject;
        partner.FromVersion.Should().NotBe(partner.ToVersion);
        partner.Items.Should().ContainSingle().Which.Should().Match<UpgradeItemResponse>(i => i.Id == $"field:{DemoOldCrm.PartnerField}"
            && i.Category == "newOnly" && i.Applicable && i.DefaultSelected && i.Properties.Single().Locale == "th", "主檔推導舊版只換地址的泰文標籤");
    }

    [Fact]
    public async Task Generate_SupplementsPermissions()
    {
        fx.Generated();
        var groups = await GroupIds();

        var quality = await Module("quality-issue");
        var qp = await Permissions("quality-issue");
        // pb4 D-08：不良率對回報 reporter（Demo 的 floor）隱藏；責任單位對業務唯讀那條刪除（業務群組不在品質管理）
        qp.Fields.Should().Equal(new FieldPermissionDto(Field(quality, "不良率").Id, groups["floor"], FieldAccess.Hidden));
        var critical = Field(quality, "嚴重度").Options.Single(o => o.Label.Resolve("zh-TW") == "重大");
        qp.Options.Single(o => o.OptionId == critical.Id).GroupIds.Should().Equal(groups["qa"]);
        qp.Groups.Single(g => g.GroupId == groups["qa"]).Privileges.Add.Should().BeTrue("積木包帶的 qa 權限仍在");

        // 銷售訂單：開啟後補 qa、floor、planner 唯讀（不看價）；套件的業務、主管、查詢（對到倉管）三列不被蓋掉
        var op = await Permissions("sales-order");
        foreach (var key in new[] { "qa", "floor", "planner" })
        {
            var row = op.Groups.Single(g => g.GroupId == groups[key]);
            row.Privileges.Should().Be(new PrivilegesDto(true, false, false, false, false, false, false), key);
            row.Scope.Should().Be(DataScope.All, key);
        }
        op.Groups.Single(g => g.GroupId == groups["sales"]).Scope.Should().Be(DataScope.Own, "Demo 改成本人（積木包預設全部，pb2 設計 D-19）");
        op.Groups.Single(g => g.GroupId == groups["sales-manager"]).Scope.Should().Be(DataScope.All);
        op.Groups.Single(g => g.GroupId == groups["sales"]).Privileges.Pricing.Should().BeTrue();
        op.Groups.Single(g => g.GroupId == groups["sales-manager"]).Privileges.Delete.Should().BeTrue();
        op.Groups.Single(g => g.GroupId == groups["warehouse"]).Privileges.Should().Be(new PrivilegesDto(true, false, false, false, true, true, false),
            "銷售查詢對到倉管：讀＋列印＋看價，倉管轉出貨才複製得到訂單單價（pb3 TD-04）");
    }

    [Fact]
    public async Task Generate_InventoryViewers_OnlyReadItemsWarehousesAndShipments()
    {
        fx.Generated();
        var groups = await GroupIds();
        var readOnly = new PrivilegesDto(true, false, false, false, false, false, false);
        foreach (var key in new[] { "master-item", "inv-warehouse", "inv-shipment" })
            (await Permissions(key)).Groups.Single(g => g.GroupId == groups["inv-viewer"]).Privileges.Should().Be(readOnly, key);
        foreach (var key in new[] { "inv-adjust", "inv-move", "inv-receipt", "pur-po" })
            (await Permissions(key)).Groups.Where(g => g.GroupId == groups["inv-viewer"]).Should().OnlyContain(g => g.Privileges.IsEmpty, key);

        // 生管不再是倉管組成員（倉管能過帳調整單）
        var members = await fx.Host.Db.Context.Set<UserGroupMapping>().AsNoTracking().Where(m => m.GroupId == groups["warehouse"]).Select(m => m.UserId).ToListAsync();
        members.Should().NotContain("planner01");
    }

    [Fact]
    public async Task P0_19_DemoItems_FollowTheItemMasterRules()
    {
        fx.Generated();
        var items = await fx.Records("master-item");
        var no = await fx.Key("master-item", "品號");
        var type = await fx.Key("master-item", "品項類型");
        var category = await fx.Key("master-item", "分類");
        var supply = await fx.Key("master-item", "供應方式");
        var style = await fx.Key("master-item", "所屬款式");
        var goods = await fx.Opt("master-item", "品項類型", "實物");
        var service = await fx.Opt("master-item", "品項類型", "服務");
        var raw = await fx.Opt("master-item", "分類", "原料");
        var make = await fx.Opt("master-item", "供應方式", "自製");
        var buy = await fx.Opt("master-item", "供應方式", "外購");

        items.Should().NotBeEmpty().And.OnlyContain(i => DemoGeneratedFixture.Text(i, type) == goods || DemoGeneratedFixture.Text(i, type) == service, "每筆品項都有品項類型");
        items.Select(i => DemoGeneratedFixture.Text(i, no)).Should().OnlyHaveUniqueItems("同一品號只有一筆品項").And.NotContainNulls();
        items.Where(i => DemoGeneratedFixture.Text(i, category) == raw).Should().NotBeEmpty().And.OnlyContain(i => DemoGeneratedFixture.Text(i, supply) == buy, "原料是外購");
        var services = items.Where(i => DemoGeneratedFixture.Text(i, type) == service).ToList();
        services.Should().HaveCountGreaterThanOrEqualTo(3).And.OnlyContain(i => DemoGeneratedFixture.Text(i, supply) == null, "服務品項不設供應方式");
        var styles = (await fx.Records("master-item-style")).Select(s => s.Id).ToHashSet();
        items.Select(i => Ref(i, style)).OfType<long>().Where(styles.Contains).GroupBy(id => id)
            .Should().Contain(g => g.Count() >= 2, "至少一筆款式底下有 2 筆以上品項");

        var byId = items.ToDictionary(i => i.Id);
        var workOrderItem = await fx.Key("prod-workorder", "品項");
        var workOrders = await fx.Records("prod-workorder");
        workOrders.Should().NotBeEmpty().And.OnlyContain(w => Ref(w, workOrderItem) != null);
        workOrders.Select(w => byId[Ref(w, workOrderItem)!.Value])
            .Should().OnlyContain(i => DemoGeneratedFixture.Text(i, type) == goods && DemoGeneratedFixture.Text(i, supply) == make, "被工令參照的品項都是實物且自製");

        // 期初盤點與所有庫存單據明細（含 MES 出貨單）沒有服務品項
        var serviceIds = services.Select(i => i.Id).ToHashSet();
        foreach (var key in new[] { "inv-adjust-line", "inv-receipt-line", "inv-shipment-line", "inv-move" })
        {
            var referenced = (await ItemRefs(key)).ToList();
            referenced.Should().NotBeEmpty(key).And.NotContain(id => serviceIds.Contains(id), key);
        }
    }

    [Fact]
    public async Task S2eB2_ConfirmedOrdersHaveAutoWorkorders_NoLineHasTwoLiveWorkorders()
    {
        // s2e §7.1 b2：生產劇本接手訂單確認時自動建出的工令，不再另挑列新建；取消的訂單先取消它的工令
        var workOrders = await fx.Records("prod-workorder");
        var line = await fx.Key("prod-workorder", "來源訂單明細");
        var status = await fx.Key("prod-workorder", "狀態");
        var cancelled = (await Module("prod-workorder")).Blocks.SelectMany(b => b.Fields).Single(f => f.Key == status)
            .Options.Single(o => o.Label.Resolve("zh-TW") == "已取消").Value;
        var live = workOrders.Where(w => DemoGeneratedFixture.Text(w, status) != cancelled).ToList();
        live.Where(w => Ref(w, line) is not null).Should().NotBeEmpty("有訂單確認時自動建出的工令");
        live.Select(w => Ref(w, line)).OfType<long>().GroupBy(x => x).Should().OnlyContain(g => g.Count() == 1, "同一訂單明細不會有兩張未取消的工令");
        workOrders.Any(w => Ref(w, line) != null && DemoGeneratedFixture.Text(w, status) == cancelled).Should().BeTrue(
            "取消的訂單，它自動建出的工令先被取消");
    }

    [Fact]
    public async Task S2eB2_WorkorderReceiptWarehouseIsFinishedGoods()
    {
        // 代做 #4：發放時指定的入庫倉明確是「成品倉」，不靠倉庫建立順序
        var name = await fx.Key("inv-warehouse", "名稱");
        var finished = (await fx.Records("inv-warehouse")).Single(w => DemoGeneratedFixture.Text(w, name) == "成品倉").Id;
        var key = await fx.Key("prod-workorder", "入庫倉");
        var chosen = (await fx.Records("prod-workorder")).Select(w => Ref(w, key)).OfType<long>().ToList();
        chosen.Should().NotBeEmpty().And.OnlyContain(id => id == finished);
    }

    private static long? Ref(DynamicRecordResponse r, string key) =>
        r.Values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number } v ? v.GetInt64() : null;

    /// <summary>模組所有記錄（含明細模組）的「品項」欄位值；沒填的略過。</summary>
    private async Task<IEnumerable<long>> ItemRefs(string moduleKey)
    {
        var field = Field(await Module(moduleKey), "品項").Key;
        var db = fx.Host.Db.Context;
        var moduleId = (await db.Set<Module>().AsNoTracking().SingleAsync(m => m.Key == moduleKey)).Id;
        var json = await db.Set<Domain.Entities.Dynamic.Record>().AsNoTracking().Where(r => r.ModuleId == moduleId && !r.DeleteFlag)
            .Select(r => r.ValuesJson).ToListAsync();
        return json.Select(j => JsonDocument.Parse(j).RootElement.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt64() : (long?)null).OfType<long>();
    }

    [Fact]
    public async Task Generate_ExistingOrderModule_Conflict_NothingChanged()
    {
        await using var host = await DemoTestHost.CreateAsync();
        (await host.Send(new CreateModuleRequest("sales-order", Text("自建訂單"), null, null))).IsSuccess.Should().BeTrue();
        var db = host.Db.Context;
        var modules = await db.Set<Module>().AsNoTracking().CountAsync();
        var sequences = await db.Set<NumberSequence>().AsNoTracking().CountAsync();
        var privileges = await db.Set<GroupProgramPrivilege>().AsNoTracking().CountAsync();

        var r = await host.Send(new GenerateDemoDataRequest(DemoTestHost.Today));

        r.IsConflict.Should().BeTrue();
        r.Message.Should().Be("已有相同的資料，未產生 Demo 資料");
        ((DemoConflicts)r.Data!).Items.Should().Contain("模組代碼 sales-order 已存在");
        (await db.Set<Module>().AsNoTracking().CountAsync()).Should().Be(modules);
        (await db.Set<NumberSequence>().AsNoTracking().CountAsync()).Should().Be(sequences);
        (await db.Set<GroupProgramPrivilege>().AsNoTracking().CountAsync()).Should().Be(privileges);
    }

    [Fact]
    public async Task Generate_MasterModuleKeyAlreadyTaken_Conflict_NothingChanged()
    {
        // §11.5：共用主檔還沒開，它的模組代碼卻已被別的模組用掉，產生前就列出衝突
        await using var host = await DemoTestHost.CreateAsync();
        (await host.Send(new CreateModuleRequest("master-partner", Text("自建往來對象"), null, null))).IsSuccess.Should().BeTrue();
        var db = host.Db.Context;
        var modules = await db.Set<Module>().AsNoTracking().CountAsync();

        var r = await host.Send(new GenerateDemoDataRequest(DemoTestHost.Today));

        r.IsConflict.Should().BeTrue();
        var items = ((DemoConflicts)r.Data!).Items;
        items.Should().Contain("模組代碼 master-partner 已存在");
        items.Should().NotContain(i => i.Contains("master-contact") || i.Contains("master-employment"));
        (await db.Set<Module>().AsNoTracking().CountAsync()).Should().Be(modules);
    }

    [Fact]
    public async Task Preflight_AnExistingCustomerExtension_IsNoLongerAConflict()
    {
        // s2d-1f：MES 的客戶改用共用主檔往來對象，Demo 不再擴充核心實體 test.entity
        await using var host = await DemoTestHost.CreateAsync();
        (await host.Send(new CreateModuleRequest("cust-x", Text("客戶擴充"), null, null, ModuleKind.Extension, "test.entity")))
            .IsSuccess.Should().BeTrue();

        (await host.Services.GetRequiredService<DemoPreflight>().ConflictsAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Preflight_NothingBeforeGenerate()
    {
        await using var host = await DemoTestHost.CreateAsync();
        var preflight = host.Services.GetRequiredService<DemoPreflight>();

        (await preflight.AllPresentAsync(CancellationToken.None)).Should().BeFalse();
        (await preflight.ConflictsAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Preflight_AllPresent_AfterGenerate()
    {
        fx.Generated();
        var preflight = fx.Host.Services.GetRequiredService<DemoPreflight>();

        (await preflight.ConflictsAsync(CancellationToken.None)).Count.Should().BeGreaterThanOrEqualTo(8);
        (await preflight.AllPresentAsync(CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task Demo_PlannerReadsOrderCustomer_ManagerReadsWorkOrders()
    {
        // pb4 D-12a、D-12b 回歸鎖：生產拿掉往來對象貢獻與業務兩群組後，生管讀訂單仍看得到客戶名稱、業務主管仍列得到工令
        fx.Generated();
        var customer = await fx.Key("sales-order", "客戶");
        var order = (await fx.Records("sales-order", "planner01")).First();
        var full = (DynamicRecordResponse)(await fx.As("planner01", new GetRecordRequest(order.Id))).Data!;
        full.References[customer].State.Should().NotBe("restricted");
        full.References[customer].Title.Should().NotBeNullOrEmpty();

        (await fx.Records("prod-workorder", "manager01")).Should().NotBeEmpty("AdjustProductionPermissionsAsync 替業務主管補工令唯讀");
    }

    [Fact]
    public async Task Demo_SalesManagerSeesProductionWorkOrderReports()
    {
        // pb4：生產報表 mesWoStatus、mesOverdueWo 隨生產查詢分享給業務，Demo 另外分享給業務主管，manager01 仍看得到
        fx.Generated();
        var visible = (List<ReportItem>)(await fx.As("manager01", new GetReportsRequest())).Data!;

        visible.Select(r => r.Name.Resolve("zh-TW")).Should().Contain(["工令狀態分布", "逾期未完工工令"]);
        var groups = await GroupIds();
        foreach (var report in visible.Where(r => r.Name.Resolve("zh-TW") is "工令狀態分布" or "逾期未完工工令"))
        {
            var shared = await fx.Host.Db.Context.Set<Report>().AsNoTracking().Where(r => r.Id == report.Id).SelectMany(r => r.Shares)
                .Select(s => s.GroupId).ToListAsync();
            shared.Should().BeEquivalentTo([groups["planner"], groups["floor"], groups["sales"], groups["sales-manager"]],
                "積木包分享的生管、現場、生產查詢（Demo 業務群組）不能被蓋掉，只多一個業務主管");
        }
    }
}

/// <summary>套用升級（要寫入，複製共用的產生結果自己一份）。</summary>
public class DemoOldCrmUpgradeTests
{
    /// <summary>P0-22（驗收修訂）：推導的舊版客戶開發、銷售與採購在品項主檔下照常升版（pb2 起報價明細在銷售）。</summary>
    [Fact]
    public async Task P0_22_DerivedOldCrm_UpgradesOntoTheItemMaster()
    {
        await using var host = await DemoSnapshot.CreateHostAsync();
        static List<string> Selected(IEnumerable<UpgradeItemResponse> items) => [.. items.Where(i => i.Applicable && i.DefaultSelected).Select(i => i.Id)];
        foreach (var appId in new[] { DemoCatalog.CrmAppId, DemoCatalog.SalesAppId, DemoCatalog.PurchaseAppId })
        {
            var preview = (UpgradePreview)(await host.Send(new PreviewAppUpgradeRequest(appId, new UpgradeBody(null, null)))).Data!;
            preview.Blockers.Should().BeEmpty(appId);
            preview.CanApply.Should().BeTrue(appId);
            var applied = await host.Send(new ApplyAppUpgradeRequest(appId, new UpgradeApplyBody(preview.Token, Selected(preview.Items), null, null,
                preview.Masters.ToDictionary(m => m.Id, m => Selected(m.Items)))));
            applied.IsSuccess.Should().BeTrue(appId + applied.Message + string.Join(";", applied.Errors.Select(e => $"{e.Key}:{string.Join(",", e.Value)}")));
        }

        var line = (ModuleDetailResponse)(await host.Send(new GetModuleRequest("sales-quote-line"))).Data!;
        line.Blocks.SelectMany(b => b.Fields).Single(f => f.Label.Resolve("zh-TW") == "品項").Config.RefTarget!.Key.Should().Be("master-item");
        var item = await host.Db.Context.Set<App>().AsNoTracking().SingleAsync(a => a.Key == "item");
        item.Status.Should().Be(AppStatus.Open);
    }
}

/// <summary>共用主檔有有效記錄時列為衝突（要軟刪記錄，複製共用的產生結果自己一份）。</summary>
public class DemoStructureSharedMasterPreflightTests
{
    [Fact]
    public async Task Preflight_SharedMasterWithLiveRecords_Conflicts_ButNotWhenAllSoftDeleted()
    {
        await using var host = await DemoSnapshot.CreateHostAsync();
        var preflight = host.Services.GetRequiredService<DemoPreflight>();
        var db = host.Db.Context;
        var masterModules = await db.Set<Module>().AsNoTracking().Where(m => m.Key.StartsWith("master-")).Select(m => m.Id).ToListAsync();

        (await preflight.ConflictsAsync(CancellationToken.None)).Should().Contain(c => c == DemoMessages.MasterHasRecords("partner", "master-partner"),
            "共用主檔還有有效記錄");

        await db.Set<Domain.Entities.Dynamic.Record>().Where(r => masterModules.Contains(r.ModuleId)).ExecuteUpdateAsync(s => s.SetProperty(r => r.DeleteFlag, true));

        (await preflight.ConflictsAsync(CancellationToken.None)).Should().NotContain(c => c.Contains("已有記錄"), "全部軟刪除後不算有記錄");
    }
}
