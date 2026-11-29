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
        var no = await fx.Key("mes-equipment", "設備編號");
        var equipment = await fx.Records("mes-equipment");
        equipment.Select(r => DemoGeneratedFixture.Text(r, no)).Should().BeEquivalentTo(Enumerable.Range(1, 12).Select(i => $"EQ-{i:0000}"));
        equipment.Should().OnlyContain(r => r.HostKey == null);

        // MES 的客戶是共用主檔往來對象（s2d-1f），信用等級與網站是 MES 貢獻的欄位
        const string partner = "master-partner";
        var credit = await fx.Key(partner, "信用等級");
        var site = await fx.Key(partner, "網站");
        var customers = (await fx.Records(partner)).Where(p => DemoGeneratedFixture.Text(p, credit) is not null).ToList();
        customers.Should().HaveCount(8);
        customers.Select(c => DemoGeneratedFixture.Text(c, credit)).Distinct().Should().HaveCount(3);
        customers.Select(c => DemoGeneratedFixture.Text(c, site)).Should().OnlyHaveUniqueItems().And.OnlyContain(s => s!.EndsWith(".example.com"));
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
        // pb2：訂單在銷售；訂單劇本直接建的訂單與出貨單都是生產的客戶（報價轉出的訂單屬客戶開發的客戶，另由客戶開發情境測）
        var fromQuote = await fx.Key("sales-order", "來源報價單");
        foreach (var module in new[] { "sales-order", "mes-shipment" })
        {
            var customer = await fx.Key(module, "客戶");
            var records = (await fx.Records(module))
                .Where(r => module != "sales-order" || r.Values.GetValueOrDefault(fromQuote) is not { ValueKind: System.Text.Json.JsonValueKind.Number }).ToList();
            records.Should().NotBeEmpty(module);
            records.Should().OnlyContain(r => mesCustomers.Contains(Id(r, customer) ?? 0), module);
        }
    }

    [Fact]
    public async Task Care_30To80_AtLeast2PerEquipment_NextDateSpread()
    {
        fx.Generated();
        var machine = await fx.Key("mes-equipment-care", "設備");
        var careDate = await fx.Key("mes-equipment-care", "保養日期");
        var next = await fx.Key("mes-equipment-care", "下次保養日");
        var cares = await fx.Records("mes-equipment-care");

        cares.Count.Should().BeInRange(30, 80);
        var equipmentIds = (await fx.Records("mes-equipment")).Select(r => r.Id).ToHashSet();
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
        var care = await fx.Key("mes-equipment-care-part", "保養紀錄");
        var careIds = (await fx.Records("mes-equipment-care")).Select(c => c.Id).ToHashSet();
        var parts = await fx.Records("mes-equipment-care-part");

        parts.Count.Should().BeGreaterThanOrEqualTo(5);
        parts.Should().OnlyContain(p => careIds.Contains(Id(p, care) ?? 0));
    }

    [Fact]
    public async Task Equipment_LastCareDate_MatchesLatestCare()
    {
        fx.Generated();
        var machine = await fx.Key("mes-equipment-care", "設備");
        var careDate = await fx.Key("mes-equipment-care", "保養日期");
        var last = await fx.Key("mes-equipment", "上次保養日");
        var latest = (await fx.Records("mes-equipment-care")).GroupBy(c => Id(c, machine)!.Value)
            .ToDictionary(g => g.Key, g => g.Max(c => Date(DemoGeneratedFixture.Text(c, careDate))));

        foreach (var info in await fx.Records("mes-equipment"))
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
        var severity = await fx.Key("mes-quality", "嚴重度");
        var status = await fx.Key("mes-quality", "狀態");
        var critical = await fx.Opt("mes-quality", "嚴重度", "重大");
        var closed = await fx.Opt("mes-quality", "狀態", "結案");
        var issues = await fx.Records("mes-quality");

        issues.Should().HaveCount(30);
        issues.Count(q => q.CreatedUserId == "qa01").Should().Be(20);
        issues.Count(q => DemoGeneratedFixture.Text(q, severity) == critical).Should().Be(6);
        issues.Where(q => DemoGeneratedFixture.Text(q, severity) == critical).Should().OnlyContain(q => q.CreatedUserId == "qa01");
        issues.Count(q => DemoGeneratedFixture.Text(q, severity) == critical && DemoGeneratedFixture.Text(q, status) != closed)
            .Should().BeGreaterThanOrEqualTo(2);
        var reportDate = await fx.Key("mes-quality", "發現日期");
        var expected = new Dictionary<string, string>
        {
            ["開立"] = await fx.Opt("mes-quality", "狀態", "開立"),
            ["處置中"] = await fx.Opt("mes-quality", "狀態", "處置中"),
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
        var order = await fx.Key("mes-quality", "訂單");
        var reportDate = await fx.Key("mes-quality", "發現日期");
        var orderDate = await fx.Key("sales-order", "訂單日期");
        var orders = (await fx.Records("sales-order")).ToDictionary(o => o.Id);

        foreach (var q in await fx.Records("mes-quality"))
        {
            var found = Date(DemoGeneratedFixture.Text(q, reportDate));
            found.Should().BeOnOrAfter(Today.AddDays(-60)).And.BeBefore(Today);
            Date(DemoGeneratedFixture.Text(orders[Id(q, order)!.Value], orderDate)).Should().BeBefore(found);
        }
    }

    [Fact]
    public async Task Quality_FieldPermissions()
    {
        fx.Generated();
        var defectRate = await fx.Key("mes-quality", "不良率");
        var floor = await fx.Records("mes-quality", "floor01");
        floor.Should().NotBeEmpty().And.OnlyContain(q => !q.Values.ContainsKey(defectRate));
        (await fx.Records("mes-quality", "qa01")).Should().Contain(q => q.Values.GetValueOrDefault(defectRate) != null);

        var sales = await Schema("sales01", "mes-quality");
        sales.Blocks.SelectMany(b => b.Fields).Single(f => f.Label.Resolve("zh-TW") == "責任單位").Config.ReadOnly.Should().BeTrue();
        var floorSchema = await Schema("floor01", "mes-quality");
        // schema 仍列出選項（顯示既有值用），不能選的 Active = false
        floorSchema.Blocks.SelectMany(b => b.Fields).Single(f => f.Label.Resolve("zh-TW") == "嚴重度").Options
            .Where(o => o.Active).Select(o => o.Label.Resolve("zh-TW")).Should().NotContain("重大").And.Contain("輕微");
    }

    /// <summary>pb2：銷售訂單不再有「品質異常筆數」彙總（來源在生產）；品質異常的「訂單」是生產參照銷售訂單的整合欄位，30 筆都指到銷售訂單。</summary>
    [Fact]
    public async Task Quality_RefersToSalesOrders_ThroughTheIntegration()
    {
        fx.Generated();
        var order = await fx.Key("mes-quality", "訂單");
        var orders = (await fx.Records("sales-order")).Select(o => o.Id).ToHashSet();
        var issues = await fx.Records("mes-quality");

        issues.Should().HaveCount(30);
        issues.Should().OnlyContain(q => orders.Contains(Id(q, order) ?? 0));
    }
}
