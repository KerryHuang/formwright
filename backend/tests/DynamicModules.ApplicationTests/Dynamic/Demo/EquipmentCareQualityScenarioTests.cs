using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordHistory;
using DynamicModules.Application.Dynamic.SchemaService.Data;
using DynamicModules.Application.Dynamic.SchemaService.Queries.GetModuleSchema;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

[Collection(DemoGeneratedCollection.Name)]
public class EquipmentCareQualityScenarioTests(DemoGeneratedFixture fx)
{
    private static readonly DateOnly Today = DemoTestHost.Today;

    private static DateOnly Date(string? s) => DateOnly.ParseExact(s!, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static long? Id(DynamicRecordResponse r, string key) =>
        r.Values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number } v ? v.GetInt64() : null;

    private async Task<IReadOnlyList<RecordHistoryResponse>> History(long id) =>
        ((PagedResponse<RecordHistoryResponse>)(await fx.Host.Send(new GetRecordHistoryRequest(id, 1, 200, "zh-TW"))).Data!).Items;

    private async Task<ModuleSchemaResponse> Schema(string userId, string module) =>
        (ModuleSchemaResponse)(await fx.As(userId, new GetModuleSchemaRequest(module))).Data!;

    [Fact]
    public async Task Equipment_12_MesCustomers_8()
    {
        fx.Generated();

        // 設備是 MES 自己的模組（s2d-0），不是核心實體的擴充資料
        var no = await fx.Key("master-equipment", "設備編號");
        var equipment = await fx.Records("master-equipment");
        equipment.Select(r => DemoGeneratedFixture.Text(r, no)).Should().BeEquivalentTo(Enumerable.Range(1, 12).Select(i => $"EQ-{i:0000}"));
        equipment.Should().OnlyContain(r => r.HostKey == null);

        // MES 的客戶是共用主檔往來對象（s2d-1f），信用等級是銷售貢獻的欄位、網站是基本欄位
        const string partner = "master-partner";
        var credit = await fx.Key(partner, "信用等級");
        var site = await fx.Key(partner, "網站");
        var customers = (await fx.Records(partner)).Where(p => DemoGeneratedFixture.Text(p, credit) is not null).ToList();
        customers.Should().HaveCount(8);
        customers.Select(c => DemoGeneratedFixture.Text(c, credit)).Distinct().Should().HaveCount(3);
        customers.Select(c => DemoGeneratedFixture.Text(c, site)).Should().OnlyHaveUniqueItems().And.OnlyContain(s => s!.EndsWith(".example.com"));
        // 供應商也有網站（#161）；採購付款條件只有主檔情境替供應商填
        var terms = await fx.Key(partner, "採購付款條件");
        var suppliers = (await fx.Records(partner)).Where(p => DemoGeneratedFixture.Text(p, terms) is not null).ToList();
        suppliers.Should().NotBeEmpty();
        suppliers.Select(s => DemoGeneratedFixture.Text(s, site)).Should().OnlyHaveUniqueItems()
            .And.OnlyContain(s => s != null && s.EndsWith(".example.com"));
        var name = await fx.Key(partner, "名稱");
        customers.Select(c => DemoGeneratedFixture.Text(c, name)).Should().Contain(["嵐岳精密", "晨曦機械"], "MES 自己的客戶沿用原本的虛構名稱，另外有與 CRM 共用的公司");
    }

    [Fact]
    public async Task MesDocuments_ReferToTheMesCustomers()
    {
        fx.Generated();

        const string partner = "master-partner";
        var credit = await fx.Key(partner, "信用等級");
        var mesCustomers = (await fx.Records(partner)).Where(p => DemoGeneratedFixture.Text(p, credit) is not null).Select(p => p.Id).ToHashSet();
        // pb2：訂單在銷售；訂單劇本直接建的訂單都是生產的客戶（報價轉出的訂單屬客戶開發的客戶，另由客戶開發情境測）。pb3 起生產沒有出貨單（D-08）
        var fromQuote = await fx.Key("sales-order", "來源報價單");
        var customer = await fx.Key("sales-order", "客戶");
        var records = (await fx.Records("sales-order"))
            .Where(r => r.Values.GetValueOrDefault(fromQuote) is not { ValueKind: System.Text.Json.JsonValueKind.Number }).ToList();
        records.Should().NotBeEmpty();
        records.Should().OnlyContain(r => mesCustomers.Contains(Id(r, customer) ?? 0));
    }

    [Fact]
    public async Task Care_30To80_AtLeast2PerEquipment_NextDateSpread()
    {
        fx.Generated();
        var machine = await fx.Key("maint-care", "設備");
        var careDate = await fx.Key("maint-care", "保養日期");
        var next = await fx.Key("maint-care", "下次保養日");
        var cares = await fx.Records("maint-care");

        cares.Count.Should().BeInRange(30, 80);
        var equipmentIds = (await fx.Records("master-equipment")).Select(r => r.Id).ToHashSet();
        cares.Should().OnlyContain(c => equipmentIds.Contains(Id(c, machine) ?? 0));
        var byEquipment = cares.GroupBy(c => Id(c, machine)).ToList();
        byEquipment.Should().HaveCount(12).And.OnlyContain(g => g.Count() >= 2 && g.Count() <= 6);
        cares.Should().OnlyContain(c => Date(DemoGeneratedFixture.Text(c, careDate)) < Today
                                        && Date(DemoGeneratedFixture.Text(c, careDate)) >= Today.AddDays(-180));
        var latestNext = byEquipment.Select(g => Date(DemoGeneratedFixture.Text(
            g.MaxBy(c => Date(DemoGeneratedFixture.Text(c, careDate)))!, next))).ToList();
        latestNext.Count(d => d < Today).Should().BeGreaterThanOrEqualTo(2);
        latestNext.Count(d => d >= Today && d <= Today.AddDays(6)).Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Care_Parts_CascadeTargetExists()
    {
        fx.Generated();
        var care = await fx.Key("maint-care-part", "保養紀錄");
        var careIds = (await fx.Records("maint-care")).Select(c => c.Id).ToHashSet();
        var parts = await fx.Records("maint-care-part");

        parts.Count.Should().BeGreaterThanOrEqualTo(5);
        parts.Should().OnlyContain(p => careIds.Contains(Id(p, care) ?? 0));
    }

    [Fact]
    public async Task Equipment_LastCareDate_MatchesLatestCare()
    {
        fx.Generated();
        var machine = await fx.Key("maint-care", "設備");
        var careDate = await fx.Key("maint-care", "保養日期");
        var last = await fx.Key("master-equipment", "上次保養日");
        var latest = (await fx.Records("maint-care")).GroupBy(c => Id(c, machine)!.Value)
            .ToDictionary(g => g.Key, g => g.Max(c => Date(DemoGeneratedFixture.Text(c, careDate))));

        foreach (var info in await fx.Records("master-equipment"))
        {
            Date(DemoGeneratedFixture.Text(info, last)).Should().Be(latest[info.Id], info.Title);
            (await History(info.Id)).Should().Contain(h => h.Operation == "update" && h.ChangedUserId == "maint01"
                                                           && h.FieldLabel!.Resolve("zh-TW") == "上次保養日");
        }
    }

    [Fact]
    public async Task Quality_30_CriticalOpen_AtLeast2()
    {
        fx.Generated();
        var severity = await fx.Key("quality-issue", "嚴重度");
        var status = await fx.Key("quality-issue", "狀態");
        var critical = await fx.Opt("quality-issue", "嚴重度", "重大");
        var closed = await fx.Opt("quality-issue", "狀態", "結案");
        var issues = await fx.Records("quality-issue");

        issues.Should().HaveCount(30);
        issues.Count(q => q.CreatedUserId == "qa01").Should().Be(20);
        issues.Count(q => DemoGeneratedFixture.Text(q, severity) == critical).Should().Be(6);
        issues.Where(q => DemoGeneratedFixture.Text(q, severity) == critical).Should().OnlyContain(q => q.CreatedUserId == "qa01");
        issues.Count(q => DemoGeneratedFixture.Text(q, severity) == critical && DemoGeneratedFixture.Text(q, status) != closed)
            .Should().BeGreaterThanOrEqualTo(2);
        var reportDate = await fx.Key("quality-issue", "發現日期");
        var expected = new Dictionary<string, string>
        {
            ["開立"] = await fx.Opt("quality-issue", "狀態", "開立"),
            ["處置中"] = await fx.Opt("quality-issue", "狀態", "處置中"),
            ["結案"] = closed
        };
        foreach (var q in issues)
        {
            var days = Today.DayNumber - Date(DemoGeneratedFixture.Text(q, reportDate)).DayNumber;
            var label = days > 20 ? "結案" : days >= 7 ? "處置中" : "開立";
            DemoGeneratedFixture.Text(q, status).Should().Be(expected[label], q.Title);
        }
    }

    [Fact]
    public async Task Quality_OrderBeforeReportDate()
    {
        fx.Generated();
        var order = await fx.Key("quality-issue", "訂單");
        var reportDate = await fx.Key("quality-issue", "發現日期");
        var orderDate = await fx.Key("sales-order", "訂單日期");
        var orders = (await fx.Records("sales-order")).ToDictionary(o => o.Id);

        foreach (var q in await fx.Records("quality-issue"))
        {
            var found = Date(DemoGeneratedFixture.Text(q, reportDate));
            found.Should().BeOnOrAfter(Today.AddDays(-60)).And.BeBefore(Today);
            Date(DemoGeneratedFixture.Text(orders[Id(q, order)!.Value], orderDate)).Should().BeBefore(found);
        }
    }

    [Fact]
    public async Task Demo_EquipmentHasCategoryAndOneInactive()
    {
        // pb4 D-16、PB4-28：設備主檔基本欄位有類別、型號、放置地點，其中一台停用
        fx.Generated();
        const string module = "master-equipment";
        var category = await fx.Key(module, "類別");
        var model = await fx.Key(module, "型號");
        var location = await fx.Key(module, "放置地點");
        var active = await fx.Key(module, "啟用");
        var equipment = await fx.Records(module);

        equipment.Should().OnlyContain(r => !string.IsNullOrEmpty(DemoGeneratedFixture.Text(r, category))
                                            && !string.IsNullOrEmpty(DemoGeneratedFixture.Text(r, model))
                                            && !string.IsNullOrEmpty(DemoGeneratedFixture.Text(r, location)));
        equipment.Select(r => DemoGeneratedFixture.Text(r, category)).Distinct().Should().HaveCountGreaterThan(1);
        equipment.Count(r => r.Values[active]!.Value.ValueKind == JsonValueKind.False).Should().Be(1);
    }

    [Fact]
    public async Task Demo_QualityIssues_TenWithWorkOrder_AllWithItem()
    {
        // pb4 D-16、D-10：10 筆填工令（不是草稿或取消、建立日不晚於發現日期；品項、訂單跟著工令），30 筆都有品項
        fx.Generated();
        var workOrder = await fx.Key("quality-issue", "工令");
        var item = await fx.Key("quality-issue", "品項");
        var order = await fx.Key("quality-issue", "訂單");
        var reportDate = await fx.Key("quality-issue", "發現日期");
        var woStatus = await fx.Key("prod-workorder", "狀態");
        var woItem = await fx.Key("prod-workorder", "品項");
        var woOrder = await fx.Key("prod-workorder", "來源訂單");
        string[] excluded = [await fx.Opt("prod-workorder", "狀態", "草稿"), await fx.Opt("prod-workorder", "狀態", "已取消")];
        var workOrders = (await fx.Records("prod-workorder")).ToDictionary(w => w.Id);
        var items = (await fx.Records("master-item")).Select(r => r.Id).ToHashSet();
        var issues = await fx.Records("quality-issue");

        issues.Should().HaveCount(30).And.OnlyContain(q => items.Contains(Id(q, item) ?? 0));
        var linked = issues.Where(q => Id(q, workOrder) != null).ToList();
        linked.Should().HaveCount(10);
        foreach (var q in linked)
        {
            var wo = workOrders[Id(q, workOrder)!.Value];
            excluded.Should().NotContain(DemoGeneratedFixture.Text(wo, woStatus)!, q.Title);
            Date(DemoGeneratedFixture.Text(q, reportDate)).Should().BeOnOrAfter(DateOnly.FromDateTime(wo.CreatedTime), q.Title);
            Id(q, item).Should().Be(Id(wo, woItem), q.Title);
            Id(q, order).Should().Be(Id(wo, woOrder), q.Title);
        }
    }

    [Fact]
    public async Task Quality_FieldPermissions()
    {
        fx.Generated();
        var defectRate = await fx.Key("quality-issue", "不良率");
        var floor = await fx.Records("quality-issue", "floor01");
        floor.Should().NotBeEmpty().And.OnlyContain(q => !q.Values.ContainsKey(defectRate));
        (await fx.Records("quality-issue", "qa01")).Should().Contain(q => q.Values.GetValueOrDefault(defectRate) != null);

        // pb4 D-08：業務群組不在品質管理，「責任單位對業務唯讀」那條刪除（見 DemoStructureTests.Generate_SupplementsPermissions）
        var floorSchema = await Schema("floor01", "quality-issue");
        // schema 仍列出選項（顯示既有值用），不能選的 Active = false
        floorSchema.Blocks.SelectMany(b => b.Fields).Single(f => f.Label.Resolve("zh-TW") == "嚴重度").Options
            .Where(o => o.Active).Select(o => o.Label.Resolve("zh-TW")).Should().NotContain("重大").And.Contain("輕微");
    }

    /// <summary>pb2：銷售訂單不再有「品質異常筆數」彙總；品質異常的「訂單」是整合欄位（pb4 起由品質管理對銷售的整合提供），30 筆都指到銷售訂單。</summary>
    [Fact]
    public async Task Quality_RefersToSalesOrders_ThroughTheIntegration()
    {
        fx.Generated();
        var order = await fx.Key("quality-issue", "訂單");
        var orders = (await fx.Records("sales-order")).Select(o => o.Id).ToHashSet();
        var issues = await fx.Records("quality-issue");

        issues.Should().HaveCount(30);
        issues.Should().OnlyContain(q => orders.Contains(Id(q, order) ?? 0));
    }
}
