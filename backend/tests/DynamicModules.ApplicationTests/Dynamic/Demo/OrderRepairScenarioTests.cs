using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.DemoService.Commands.GenerateDemoData;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.PermissionService.Queries.GetModulePermissions;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordHistory;
using DynamicModules.Application.Dynamic.SchemaService.Data;
using DynamicModules.Application.Dynamic.SchemaService.Queries.GetModuleSchema;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

[Collection(DemoGeneratedCollection.Name)]
public class OrderRepairScenarioTests(DemoGeneratedFixture fx)
{
    private static readonly DateOnly Today = DemoTestHost.Today;

    private static DateOnly Date(string? s) => DateOnly.ParseExact(s!, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private void Generated() => fx.Generated();

    /// <summary>OrderScenario 直接建立的 40 張銷售訂單（不含由報價單轉出的，也不含出貨情境建的——那些都有備註，訂單劇本不寫備註）。</summary>
    private async Task<List<DynamicRecordResponse>> StandardOrders(string userId = "admin")
    {
        var fromQuote = await fx.Key("sales-order", "來源報價單");
        var remark = await fx.Key("sales-order", "備註");
        return [.. (await fx.Records("sales-order", userId)).Where(o => o.Values.GetValueOrDefault(fromQuote) is not { ValueKind: JsonValueKind.Number }
            && string.IsNullOrEmpty(DemoGeneratedFixture.Text(o, remark)))];
    }

    private async Task<DynamicRecordResponse> Get(long id) => (DynamicRecordResponse)(await fx.Host.Send(new GetRecordRequest(id))).Data!;

    private async Task<IReadOnlyList<RecordHistoryResponse>> History(long id) =>
        ((PagedResponse<RecordHistoryResponse>)(await fx.Host.Send(new GetRecordHistoryRequest(id, 1, 200, "zh-TW"))).Data!).Items;

    [Fact]
    public async Task Orders_40_WithLines_1To6()
    {
        Generated();
        ((DemoGenerateResult)fx.Result.Data!).Steps.Should().BeGreaterThan(90);
        var orders = await StandardOrders();

        orders.Should().HaveCount(40);
        // 停在變更中的那張多追加一列（s2f Demo），所以上限是 7
        foreach (var o in orders)
        {
            var full = await Get(o.Id);
            full.Details!["sales-order-line"].Count.Should().BeInRange(1, full.Amendment is null ? 6 : 7);
        }
    }

    [Fact]
    public async Task Orders_CreatedAtSimulatedDate()
    {
        Generated();
        var orderDate = await fx.Key("sales-order", "訂單日期");

        foreach (var o in await StandardOrders())
        {
            var date = Date(DemoGeneratedFixture.Text(o, orderDate));
            DateOnly.FromDateTime(o.CreatedTime).Should().Be(date);
            o.CreatedTime.Hour.Should().BeInRange(8, 17);
            o.CreatedUserId.Should().BeOneOf("sales01", "sales02");
            o.Title.Should().StartWith($"SO-{date:yyyyMM}-");
        }
    }

    [Fact]
    public async Task Orders_StatusMix_AndOverdue()
    {
        Generated();
        var status = await fx.Key("sales-order", "狀態");
        var due = await fx.Key("sales-order", "交期");
        var labels = new[] { "草稿", "已確認", "已出貨", "已完成", "已取消", "變更中" };
        var opts = new Dictionary<string, string>();
        foreach (var l in labels) opts[await fx.Opt("sales-order", "狀態", l)] = l;
        var orders = await StandardOrders();

        var byStatus = orders.Select(o => opts[DemoGeneratedFixture.Text(o, status)!]).ToList();
        byStatus.Distinct().Should().BeEquivalentTo(labels);
        byStatus.Count(s => s == "已取消").Should().Be(2);
        orders.Count(o => Date(DemoGeneratedFixture.Text(o, due)) < Today
                          && opts[DemoGeneratedFixture.Text(o, status)!] is "已確認" or "已出貨")
            .Should().BeGreaterThanOrEqualTo(4);
        var reason = await fx.Key("sales-order", "取消原因");
        orders.Where(o => opts[DemoGeneratedFixture.Text(o, status)!] == "已取消")
            .Should().OnlyContain(o => !string.IsNullOrEmpty(DemoGeneratedFixture.Text(o, reason)));
    }

    [Fact]
    public async Task Orders_ScopeAndPricing()
    {
        Generated();
        // 業務的銷售訂單範圍是「本人」、依客戶負責人（hr1b，HRM 設計 §8.5）：訂單由客戶負責人建立，業務只看到自己客戶的那些；
        // 業務主管是業務部主管、範圍本部門含下級，看到全部 40 張
        var all = await StandardOrders("manager01");
        all.Should().HaveCount(40);
        var sales01 = await StandardOrders("sales01");
        sales01.Should().NotBeEmpty().And.OnlyContain(o => o.OwnerUserId == "sales01");
        sales01.Should().HaveCount(all.Count(o => o.OwnerUserId == "sales01"));
        (await StandardOrders("sales02")).Should().HaveCount(all.Count(o => o.OwnerUserId == "sales02"))
            .And.HaveCount(40 - sales01.Count, "每張訂單的客戶負責人都是 sales01 或 sales02");

        var schema = (ModuleSchemaResponse)(await fx.As("floor01", new GetModuleSchemaRequest("sales-order"))).Data!;
        var labels = schema.Blocks.SelectMany(b => b.Fields).Concat(schema.Details!.SelectMany(d => d.Fields))
            .Select(f => f.Label.Resolve("zh-TW")).ToList();
        labels.Should().Contain("數量").And.NotContain(["單價", "金額", "未稅小計", "含稅總計"]);
    }

    [Fact]
    public async Task Orders_HistoryByOtherUser()
    {
        Generated();
        var managerUpdates = 0;
        var qtyChanges = 0;
        foreach (var o in await StandardOrders())
        {
            var history = await History(o.Id);
            var manager = history.Where(h => h.Operation == "update" && h.ChangedUserId == "manager01").ToList();
            managerUpdates += manager.Count;
            // 歷程時間是推進當下的模擬時間，不是建立時間
            manager.Where(h => h.ChangedTime.Date <= o.CreatedTime.Date).Should().BeEmpty();
            qtyChanges += history.Count(h => h.Operation == "update" && h.Detail != null
                                             && h.FieldLabel!.Resolve("zh-TW") == "數量" && h.ChangedUserId == o.CreatedUserId);
        }

        managerUpdates.Should().BeGreaterThan(0);
        qtyChanges.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Repairs_50_AllStatuses_GroupScope()
    {
        Generated();
        var status = await fx.Key("maint-repair", "狀態");
        var labels = new[] { "待處理", "處理中", "待驗收", "結案" };
        var opts = new Dictionary<string, string>();
        foreach (var l in labels) opts[await fx.Opt("maint-repair", "狀態", l)] = l;
        var repairs = await fx.Records("maint-repair");

        repairs.Should().HaveCount(50);
        repairs.Select(r => opts[DemoGeneratedFixture.Text(r, status)!]).Distinct().Should().BeEquivalentTo(labels);
        repairs.Count(r => r.CreatedUserId == "maint01").Should().Be(5);
        var floor = await fx.Records("maint-repair", "floor01");
        floor.Should().HaveCount(45).And.OnlyContain(r => r.CreatedUserId != "maint01");
    }

    [Fact]
    public async Task Repairs_CarryRequesterDepartmentSnapshot()
    {
        Generated();
        // 報修部門是 fromUser snapshot（HRM §21 hr1a）：建單時帶入申請人的部門；Demo 的報修人都在生產部
        var dept = await fx.Key("maint-repair", "報修部門");
        var production = await fx.Host.Db.Context.Set<Department>().AsNoTracking().SingleAsync(d => d.Code == "production");
        var repairs = await fx.Records("maint-repair");
        repairs.Should().NotBeEmpty();
        foreach (var r in repairs)
            r.Values.GetValueOrDefault(dept)?.ToString().Should().Be(production.Id.ToString(CultureInfo.InvariantCulture), $"報修單 {r.Id}");
    }

    [Fact]
    public async Task Repairs_ClosedHaveResolutionAndFinishDate()
    {
        Generated();
        var status = await fx.Key("maint-repair", "狀態");
        var closed = await fx.Opt("maint-repair", "狀態", "結案");
        var resolution = await fx.Key("maint-repair", "處理說明");
        var finish = await fx.Key("maint-repair", "完成日期");
        var reportDate = await fx.Key("maint-repair", "報修日期");
        var handler = await fx.Key("maint-repair", "處理人");

        var rows = (await fx.Records("maint-repair")).Where(r => DemoGeneratedFixture.Text(r, status) == closed).ToList();
        rows.Should().NotBeEmpty();
        foreach (var r in rows)
        {
            DemoGeneratedFixture.Text(r, resolution).Should().NotBeNullOrEmpty();
            var f = Date(DemoGeneratedFixture.Text(r, finish));
            f.Should().BeOnOrAfter(Date(DemoGeneratedFixture.Text(r, reportDate))).And.BeBefore(Today);
            DemoGeneratedFixture.Text(r, handler).Should().Be("maint01");
            r.ModifiedUserId.Should().Be(r.CreatedUserId, "建立者結案");
        }
    }

    [Fact]
    public async Task Repairs_RelatedRepair_Set()
    {
        Generated();
        var related = await fx.Key("maint-repair", "關聯報修單");
        var machine = await fx.Key("maint-repair", "設備");
        var repairs = (await fx.Records("maint-repair")).ToDictionary(r => r.Id);

        var linked = repairs.Values.Where(r => r.Values.GetValueOrDefault(related) is { ValueKind: JsonValueKind.Number }).ToList();
        linked.Should().HaveCount(3);
        foreach (var r in linked)
        {
            var target = repairs[r.Values[related]!.Value.GetInt64()];
            target.Values[machine]!.Value.GetInt64().Should().Be(r.Values[machine]!.Value.GetInt64());
            target.CreatedTime.Should().BeBefore(r.CreatedTime);
        }
    }
    /// <summary>報修第 1–50 筆依序挑到的設備編號：改成依實際設備數抽選後，序列必須與原本寫死 12 台時相同（Demo 資料不變）。</summary>
    private const string EquipmentSequence =
        "EQ-0004,EQ-0005,EQ-0003,EQ-0009,EQ-0008,EQ-0010,EQ-0003,EQ-0002,EQ-0012,EQ-0011," +
        "EQ-0005,EQ-0003,EQ-0010,EQ-0005,EQ-0003,EQ-0006,EQ-0005,EQ-0003,EQ-0005,EQ-0011," +
        "EQ-0002,EQ-0004,EQ-0012,EQ-0011,EQ-0008,EQ-0004,EQ-0006,EQ-0009,EQ-0003,EQ-0009," +
        "EQ-0012,EQ-0003,EQ-0002,EQ-0008,EQ-0003,EQ-0009,EQ-0010,EQ-0001,EQ-0004,EQ-0002," +
        "EQ-0001,EQ-0004,EQ-0012,EQ-0008,EQ-0012,EQ-0007,EQ-0011,EQ-0003,EQ-0012,EQ-0001";

    [Fact]
    public async Task Repairs_EquipmentSequence_Unchanged()
    {
        Generated();
        var machine = await fx.Key("maint-repair", "設備");
        var reportDate = await fx.Key("maint-repair", "報修日期");
        var no = await fx.Key("master-equipment", "設備編號");
        var equipment = (await fx.Records("master-equipment")).ToDictionary(m => m.Id, m => DemoGeneratedFixture.Text(m, no));

        var picked = (await fx.Records("maint-repair")).OrderBy(r => DemoGeneratedFixture.Text(r, reportDate))
            .Select(r => equipment[r.Values[machine]!.Value.GetInt64()]);
        string.Join(",", picked).Should().Be(EquipmentSequence);
    }

    [Fact]
    public async Task Demo_FailureBranchesAvailable()
    {
        // pb4 D-16：Demo 上可操作的失敗分支要有資料
        Generated();
        // 報修結案沒填處理說明被擋：要有一張處理中、處理說明空的報修
        var status = await fx.Key("maint-repair", "狀態");
        var working = await fx.Opt("maint-repair", "狀態", "處理中");
        var resolution = await fx.Key("maint-repair", "處理說明");
        var repairs = await fx.Records("maint-repair");
        repairs.Should().Contain(r => DemoGeneratedFixture.Text(r, status) == working
                                      && string.IsNullOrEmpty(DemoGeneratedFixture.Text(r, resolution)));

        // 回報群組選不到嚴重度「重大」：floor 在品質管理是回報（讀＋新增、本群組）
        var groups = await fx.Host.Db.Context.Set<PermissionGroup>().AsNoTracking().ToDictionaryAsync(g => g.Key, g => g.Id);
        var permissions = (ModulePermissionsResponse)(await fx.Host.Send(new GetModulePermissionsRequest("quality-issue"))).Data!;
        var floor = permissions.Groups.Single(g => g.GroupId == groups["floor"]);
        (floor.Privileges.Read, floor.Privileges.Add, floor.Privileges.Edit, floor.Scope).Should().Be((true, true, false, DataScope.Group));

        // 有報修紀錄的設備刪除被擋：要有設備被報修參照
        var machine = await fx.Key("maint-repair", "設備");
        var equipment = (await fx.Records("master-equipment")).Select(r => r.Id).ToHashSet();
        repairs.Should().Contain(r => equipment.Contains(r.Values[machine]!.Value.GetInt64()));
    }

    [Fact]
    public void Repair_PlannedWithoutEquipment_ThrowsClearError()
    {
        var plan = new DemoPlan(Today, new Random(1), new Dictionary<string, IReadOnlyList<DemoRecord>>());
        var act = () => new RepairScenario().Plan(plan);
        act.Should().Throw<InvalidOperationException>().WithMessage("*設備保養情境必須排在報修之前*");
    }
}
