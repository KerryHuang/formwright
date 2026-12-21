using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 請購單與請購轉採購單（s4p 設計 §5、§13；驗收 T-P01、T-P02、T-P06、T-P08～T-P10）。只開採購（§5.5「只開採購」組合）。
/// 群組：請購人員 sales02、sales03（範圍本人）；採購人員 sales01；採購主管 manager01；planner01 同時在請購人員與採購人員（gr1 T-GR06）。
/// gr1（狀態的可修改群組）：已送出、已轉採購只有採購人員與採購主管能改（T-GR01、T-GR02、T-GR05～T-GR07、T-GR09、T-GR20；T-GR12 系統身分由 T-P09 的自動轉移與回寫證明）。
/// </summary>
[Trait("Category", "Postgres")]
public class PurchaseRequisitionTests : IClassFixture<TestApp>
{
    private const string Conversion = "pur-pr-to-po";
    private const string RequesterA = "sales02", RequesterB = "sales03", Both = "planner01";
    private readonly TestApp _app;
    private readonly HttpClient _admin, _buyer, _manager, _a, _b;

    public PurchaseRequisitionTests(TestApp app)
    {
        _app = app;
        _admin = app.AsUser("admin");
        _buyer = app.AsUser(Buyer);
        _manager = app.AsUser(Manager);
        _a = app.AsUser(RequesterA);
        _b = app.AsUser(RequesterB);
    }

    private sealed record World(Dictionary<string, string> Modules, Dictionary<string, string> Pr, Dictionary<string, string> PrLine,
        Dictionary<string, string> Po, Dictionary<string, string> PoLine, Dictionary<string, string> Item, Dictionary<string, JsonElement> Options);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static World? _world;

    private async Task<World> WorldAsync()
    {
        await Gate.WaitAsync();
        try
        {
            if (_world is not null) return _world;
            var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/purchase/open", new
            {
                groupMap = new Dictionary<string, object>
                {
                    ["requester"] = new { mode = "create" }, ["buyer"] = new { mode = "create" },
                    ["manager"] = new { mode = "create" }, ["viewer"] = new { mode = "create" }
                }
            });
            var text = await opened.Content.ReadAsStringAsync();
            opened.StatusCode.Should().Be(HttpStatusCode.Created, text);
            await AssignAsync("請購人員", RequesterA, RequesterB, Both);
            await AssignAsync("採購人員", Buyer, Both);
            await AssignAsync("採購主管", Manager);
            var modules = JsonDocument.Parse(text).RootElement.GetProperty("modules").EnumerateArray()
                .ToDictionary(m => m.GetProperty("code").GetString()!, m => m.GetProperty("key").GetString()!);
            var pr = await JsonOf(await _admin.GetAsync($"{Base}/modules/{modules["pr"]}"));
            var options = pr.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
                .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "狀態").GetProperty("options").EnumerateArray()
                .ToDictionary(o => o.GetProperty("label").GetProperty("zh-TW").GetString()!, o => o.GetProperty("value").Clone());
            return _world = new World(modules, await FieldsByLabel(_admin, modules["pr"]), await FieldsByLabel(_admin, modules["pr-line"]),
                await FieldsByLabel(_admin, modules["po"]), await FieldsByLabel(_admin, modules["po-line"]), await FieldsByLabel(_admin, ItemModule), options);
        }
        finally { Gate.Release(); }
    }

    private async Task AssignAsync(string groupName, params string[] userIds)
    {
        var groups = await JsonOf(await _admin.GetAsync($"{Base}/admin/groups"));
        var group = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == groupName);
        var put = await _admin.PutAsJsonAsync($"{Base}/admin/groups/{group.GetProperty("id").GetInt64()}/members", new { userIds });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
    }

    private async Task<long> ItemWithSupplierAsync(World w, string name, long? supplier, decimal cost = 80)
    {
        var item = await ItemAsync(_admin, name, cost: cost, unit: "支");
        if (supplier is null) return item;
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{item}"));
        var put = await _admin.PutAsJsonAsync($"{Base}/records/{item}", new
        {
            values = new Dictionary<string, object> { [w.Item["主要供應商"]] = supplier.Value },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        return item;
    }

    private sealed record PrLine(long Item, decimal Qty, string NeedDate, long? Supplier = null);

    private async Task<JsonElement> PrAsync(World w, HttpClient c, params PrLine[] lines)
    {
        var res = await c.PostAsJsonAsync($"{Base}/modules/{w.Modules["pr"]}/records", new
        {
            values = new Dictionary<string, object>(),
            details = new Dictionary<string, object[]>
            {
                [w.Modules["pr-line"]] = lines.Select(l =>
                {
                    var v = new Dictionary<string, object> { [w.PrLine["品項"]] = l.Item, [w.PrLine["數量"]] = l.Qty, [w.PrLine["需求日"]] = l.NeedDate };
                    if (l.Supplier is { } s) v[w.PrLine["供應商"]] = s;
                    return (object)new { values = v };
                }).ToArray()
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<JsonElement> StatusAsync(World w, HttpClient c, long id, string status, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var current = await JsonOf(await c.GetAsync($"{Base}/records/{id}"));
        var res = await c.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [w.Pr["狀態"]] = w.Options[status] },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
        res.StatusCode.Should().Be(expected, await res.Content.ReadAsStringAsync());
        return expected == HttpStatusCode.OK ? await JsonOf(res) : default;
    }

    private static List<JsonElement> Lines(World w, JsonElement pr) =>
        pr.GetProperty("details").GetProperty(w.Modules["pr-line"]).EnumerateArray().OrderBy(l => l.GetProperty("id").GetInt64()).ToList();

    private static Task<HttpResponseMessage> ConvertAsync(HttpClient c, long prId, params (long Line, decimal Qty)[] lines) =>
        c.PostAsJsonAsync($"{Base}/records/{prId}/conversions/{Conversion}/convert",
            new { lines = lines.Select(l => new { sourceLineId = l.Line, quantity = l.Qty }).ToArray() });

    private async Task<string?> StatusOf(World w, long id) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values").GetProperty(w.Pr["狀態"]).GetString();

    private int PoCount(World w)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var id = db.Set<Module>().Single(m => m.Key == w.Modules["po"]).Id;
        return db.Set<Record>().Count(x => x.ModuleId == id && !x.DeleteFlag);
    }

    private static decimal Dec(JsonElement record, string key) => record.GetProperty("values").GetProperty(key).GetDecimal();
    private static long RefId(JsonElement record, string key) => record.GetProperty("values").GetProperty(key).GetInt64();
    private static string? Text(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>T-P01：三列兩家供應商 → 兩張採購單（依第一次出現順序）、預計到貨取同組最早需求日、追溯欄位、請購自動轉已轉採購；單價由品項進價帶入（§21 ⚠️ 查證）。</summary>
    [Fact]
    public async Task Requisition_splits_by_supplier_into_two_purchase_orders()
    {
        var w = await WorldAsync();
        var timber = await PartnerAsync(_admin, "甲木材行", "供應商");
        var hardware = await PartnerAsync(_admin, "乙五金行", "供應商");
        var legs = await ItemWithSupplierAsync(w, "桌腳", timber, cost: 120);
        var boards = await ItemWithSupplierAsync(w, "實木板材", timber);
        var paint = await ItemWithSupplierAsync(w, "塗料", hardware);
        var pr = await PrAsync(w, _a, new PrLine(legs, 20, "2027-01-10"), new PrLine(paint, 1, "2027-01-08"), new PrLine(boards, 3, "2027-01-12"));
        await StatusAsync(w, _a, pr.GetProperty("id").GetInt64(), "已送出");
        var lines = Lines(w, pr);
        // 轉換視窗要使用者補的欄位：供應商由分組值填入，不列（s4p1 修正第一輪必修 3）；依供應商帶的預設逐組評估，也不要求填
        var inputs = await JsonOf(await _buyer.GetAsync($"{Base}/records/{pr.GetProperty("id").GetInt64()}/conversions/{Conversion}/inputs"));
        inputs.EnumerateArray().Select(x => x.GetString()).Should().BeEmpty();

        var res = await ConvertAsync(_buyer, pr.GetProperty("id").GetInt64(), (lines[0].GetProperty("id").GetInt64(), 20), (lines[1].GetProperty("id").GetInt64(), 1), (lines[2].GetProperty("id").GetInt64(), 3));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var created = (await JsonOf(res)).GetProperty("created").EnumerateArray().ToList();
        created.Should().HaveCount(2);
        created.Select(c => c.GetProperty("groups")[0].GetString()).Should().Equal("甲木材行", "乙五金行");
        created.Select(c => c.GetProperty("lineCount").GetInt32()).Should().Equal(2, 1);

        var first = await JsonOf(await _admin.GetAsync($"{Base}/records/{created[0].GetProperty("id").GetInt64()}"));
        var second = await JsonOf(await _admin.GetAsync($"{Base}/records/{created[1].GetProperty("id").GetInt64()}"));
        RefId(first, w.Po["供應商"]).Should().Be(timber);
        Text(first, w.Po["預定交期"]).Should().Be("2027-01-10");
        RefId(second, w.Po["供應商"]).Should().Be(hardware);
        Text(second, w.Po["預定交期"]).Should().Be("2027-01-08");
        RefId(first, w.Po["來源請購單"]).Should().Be(pr.GetProperty("id").GetInt64());
        var poLines = first.GetProperty("details").GetProperty(w.Modules["po-line"]).EnumerateArray().ToList();
        poLines.Select(l => RefId(l, w.PoLine["來源請購明細"])).Should().BeEquivalentTo([lines[0].GetProperty("id").GetInt64(), lines[2].GetProperty("id").GetInt64()]);
        Dec(poLines.Single(l => RefId(l, w.PoLine["品項"]) == legs), w.PoLine["單價"]).Should().Be(120m, "§21 查證：轉換建出的明細照跑品項帶值（進價）");

        var after = await JsonOf(await _admin.GetAsync($"{Base}/records/{pr.GetProperty("id").GetInt64()}"));
        Lines(w, after).Select(l => Dec(l, w.PrLine["已轉採購量"])).Should().Equal(20m, 1m, 3m);
        Lines(w, after).Select(l => Dec(l, w.PrLine["未轉量"])).Should().AllBeEquivalentTo(0m);
        Text(after, w.Pr["狀態"]).Should().Be(w.Options["已轉採購"].GetString());
    }

    /// <summary>T-P02：一列沒有供應商 → 400，列出那一列；沒有建出採購單；已轉量不變。</summary>
    [Fact]
    public async Task Line_without_supplier_blocks_the_whole_conversion()
    {
        var w = await WorldAsync();
        var hardware = await PartnerAsync(_admin, "乙五金行", "供應商");
        var screws = await ItemWithSupplierAsync(w, "螺絲包", hardware);
        var boxes = await ItemWithSupplierAsync(w, "包裝紙箱", null);
        var pr = await PrAsync(w, _a, new PrLine(screws, 200, "2027-01-08"), new PrLine(boxes, 50, "2027-01-08"));
        await StatusAsync(w, _a, pr.GetProperty("id").GetInt64(), "已送出");
        var lines = Lines(w, pr);
        var before = PoCount(w);

        // 轉換視窗的預覽：沒有供應商的列標出來（沒有分組鍵）
        var conv = (await JsonOf(await _buyer.GetAsync($"{Base}/records/{pr.GetProperty("id").GetInt64()}/conversions")))
            .EnumerateArray().Single(c => c.GetProperty("key").GetString() == Conversion);
        conv.GetProperty("groupFields").GetString().Should().Be("供應商");
        conv.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("group").TryGetProperty("key", out _)).Should().Equal(true, false);

        var res = await ConvertAsync(_buyer, pr.GetProperty("id").GetInt64(), (lines[0].GetProperty("id").GetInt64(), 200), (lines[1].GetProperty("id").GetInt64(), 50));
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        JsonDocument.Parse(body).RootElement.GetProperty("errors").GetProperty("lines[1].sourceLineId")[0].GetString()
            .Should().Be("第 2 列的「供應商」沒有值，不能轉換");
        PoCount(w).Should().Be(before);
        var after = await JsonOf(await _admin.GetAsync($"{Base}/records/{pr.GetProperty("id").GetInt64()}"));
        Lines(w, after).Select(l => l.GetProperty("values").TryGetProperty(w.PrLine["已轉採購量"], out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0m)
            .Should().AllBeEquivalentTo(0m);
    }

    /// <summary>T-P06：請購明細「供應商」對採購人員隱藏 → 403，沒有建出任何單據。</summary>
    [Fact]
    public async Task Hidden_supplier_is_forbidden()
    {
        var w = await WorldAsync();
        var supplier = await PartnerAsync(_admin, "丙木業", "供應商");
        var item = await ItemWithSupplierAsync(w, "隱藏測試品", supplier);
        var pr = await PrAsync(w, _a, new PrLine(item, 5, "2027-01-08"));
        await StatusAsync(w, _a, pr.GetProperty("id").GetInt64(), "已送出");
        var before = PoCount(w);
        var fieldId = long.Parse(w.PrLine["供應商"][2..]);
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var buyerGroup = db.Set<UserGroupMapping>().Where(m => m.UserId == Buyer).Select(m => m.GroupId).ToList()
                .Single(g => db.Set<PermissionGroup>().Single(x => x.Id == g).NameI18n.Values.Any(v => v.Value == "採購人員"));
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = buyerGroup, FieldId = fieldId, Access = FieldAccess.Hidden });
            db.SaveForTests();
        }
        try
        {
            var res = await ConvertAsync(_buyer, pr.GetProperty("id").GetInt64(), (Lines(w, pr)[0].GetProperty("id").GetInt64(), 5));
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
            PoCount(w).Should().Be(before);
        }
        finally
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<FieldPermission>().RemoveRange(db.Set<FieldPermission>().Where(p => p.FieldId == fieldId));
            db.SaveForTests();
        }
    }

    /// <summary>T-P08：請購明細選品項 → 供應商帶主要供應商、單位帶品項預設；改成別家可存。</summary>
    [Fact]
    public async Task Line_defaults_main_supplier_and_unit()
    {
        var w = await WorldAsync();
        var timber = await PartnerAsync(_admin, "甲木材行", "供應商");
        var other = await PartnerAsync(_admin, "丙木業", "供應商");
        var legs = await ItemWithSupplierAsync(w, "桌腳", timber);
        var pr = await PrAsync(w, _a, new PrLine(legs, 20, "2027-01-10"));
        var line = Lines(w, pr).Single();
        RefId(line, w.PrLine["供應商"]).Should().Be(timber);
        RefId(line, w.PrLine["單位"]).Should().Be(await UnitIdAsync(_admin, "EA"), "品項沒有預設採購單位時帶庫存單位");

        var changed = await PrAsync(w, _a, new PrLine(legs, 20, "2027-01-10", other));
        RefId(Lines(w, changed).Single(), w.PrLine["供應商"]).Should().Be(other);
    }

    /// <summary>T-P09：部分轉維持已送出；全轉自動已轉採購；取消採購單自動退回已送出；採購主管結案後唯讀。</summary>
    [Fact]
    public async Task Auto_transition_follows_ordered_quantity_and_close_is_read_only()
    {
        var w = await WorldAsync();
        var supplier = await PartnerAsync(_admin, "甲木材行", "供應商");
        var a = await ItemWithSupplierAsync(w, "桌腳", supplier);
        var b = await ItemWithSupplierAsync(w, "板材", supplier);
        var pr = await PrAsync(w, _a, new PrLine(a, 10, "2027-01-10"), new PrLine(b, 4, "2027-01-10"));
        var id = pr.GetProperty("id").GetInt64();
        await StatusAsync(w, _a, id, "已送出");
        var lines = Lines(w, pr);

        (await ConvertAsync(_buyer, id, (lines[0].GetProperty("id").GetInt64(), 10))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await StatusOf(w, id)).Should().Be(w.Options["已送出"].GetString(), "只轉一列");
        var second = await ConvertAsync(_buyer, id, (lines[1].GetProperty("id").GetInt64(), 4));
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        (await StatusOf(w, id)).Should().Be(w.Options["已轉採購"].GetString());

        // 取消第二張採購單 → 已轉量不足，自動退回已送出
        var poId = (await JsonOf(second)).GetProperty("id").GetInt64();
        var po = await JsonOf(await _manager.GetAsync($"{Base}/records/{poId}"));
        var poStatus = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{w.Modules["po"]}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(x => x.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == w.Po["狀態"])
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "已取消").GetProperty("value").GetString()!;
        var cancel = await _manager.PutAsJsonAsync($"{Base}/records/{poId}", new
        {
            values = new Dictionary<string, object> { [w.Po["狀態"]] = poStatus, [w.Po["備註"]] = "供應商缺貨，改天再買" },
            rowVersion = po.GetProperty("rowVersion").GetString()
        });
        cancel.StatusCode.Should().Be(HttpStatusCode.OK, await cancel.Content.ReadAsStringAsync());
        (await StatusOf(w, id)).Should().Be(w.Options["已送出"].GetString());

        // 請購人員不能結案；採購主管結案後唯讀
        await StatusAsync(w, _a, id, "已結案", HttpStatusCode.BadRequest);   // 「你沒有權限執行這個狀態轉移」
        await StatusAsync(w, _manager, id, "已結案");
        var closed = await JsonOf(await _manager.GetAsync($"{Base}/records/{id}"));
        var edit = await _manager.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [w.Pr["備註"]] = "結案後再改" },
            rowVersion = closed.GetProperty("rowVersion").GetString()
        });
        // 唯讀狀態：寫入被擋或不生效，備註都不會存進去
        var stored = await JsonOf(await _manager.GetAsync($"{Base}/records/{id}"));
        Text(stored, w.Pr["備註"]).Should().BeNull(await edit.Content.ReadAsStringAsync());
        Text(stored, w.Pr["狀態"]).Should().Be(w.Options["已結案"].GetString());
    }

    /// <summary>T-P10：請購人員只看得到、改得到自己開的請購單（範圍本人）；別人的單 404。</summary>
    [Fact]
    public async Task Requester_only_sees_own_requisitions()
    {
        var w = await WorldAsync();
        var item = await ItemWithSupplierAsync(w, "範圍測試品", null);
        var mine = await PrAsync(w, _a, new PrLine(item, 1, "2027-01-10"));
        var theirs = await PrAsync(w, _b, new PrLine(item, 2, "2027-01-10"));

        var list = await JsonOf(await _a.GetAsync($"{Base}/modules/{w.Modules["pr"]}/records/paged?currentPage=1&pagesSize=100"));
        var ids = list.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToList();
        ids.Should().Contain(mine.GetProperty("id").GetInt64()).And.NotContain(theirs.GetProperty("id").GetInt64());
        (await _a.GetAsync($"{Base}/records/{theirs.GetProperty("id").GetInt64()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var put = await _a.PutAsJsonAsync($"{Base}/records/{theirs.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object> { [w.Pr["備註"]] = "改別人的單" },
            rowVersion = theirs.GetProperty("rowVersion").GetString()
        });
        put.StatusCode.Should().Be(HttpStatusCode.NotFound);
        // 採購人員看得到全部
        (await _buyer.GetAsync($"{Base}/records/{theirs.GetProperty("id").GetInt64()}")).StatusCode.Should().Be(HttpStatusCode.OK);
        // 請購人員不能轉採購單（沒有採購單新增權）：自己已送出、供應商齊全的單，直接 POST convert 也被後端 403 擋下，不建單、請購狀態不變
        var supplier = await PartnerAsync(_admin, "範圍測試供應商", "供應商");
        var ready = await PrAsync(w, _a, new PrLine(await ItemWithSupplierAsync(w, "範圍測試品二", supplier), 3, "2027-01-10"));
        var readyId = ready.GetProperty("id").GetInt64();
        await StatusAsync(w, _a, readyId, "已送出");
        var before = PoCount(w);
        var denied = await ConvertAsync(_a, readyId, (Lines(w, ready)[0].GetProperty("id").GetInt64(), 3));
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden, await denied.Content.ReadAsStringAsync());
        PoCount(w).Should().Be(before);
        (await StatusOf(w, readyId)).Should().Be(w.Options["已送出"].GetString());
        (await _a.GetAsync($"{Base}/records/{readyId}/conversions/{Conversion}/inputs")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // ---- gr1：狀態的可修改群組 ----

    private static Task<HttpResponseMessage> PutAsync(HttpClient c, JsonElement record, Dictionary<string, object> values, Dictionary<string, object[]>? details = null) =>
        c.PutAsJsonAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}", new { values, details, rowVersion = record.GetProperty("rowVersion").GetString() });

    private async Task<JsonElement> ReadAsync(HttpClient c, long id) => await JsonOf(await c.GetAsync($"{Base}/records/{id}"));

    private static object LineEdit(JsonElement line, string key, object value) =>
        new { id = line.GetProperty("id").GetInt64(), values = new Dictionary<string, object> { [key] = value }, rowVersion = line.GetProperty("rowVersion").GetString() };

    private static async Task ShouldBeStateForbidden(HttpResponseMessage res, string state)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        body.Should().Contain("StateEditForbidden").And.Contain(state);
    }

    private static bool Locked(JsonElement record) => record.TryGetProperty("stateEditLocked", out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>T-GR01、T-GR02、T-GR20：請購人員改自己的草稿可以；送出後改表頭、改明細數量、新增一列都 403，內容與 RowVersion 不變；讀單筆只有被鎖的那張帶旗標。</summary>
    [Fact]
    public async Task Requester_edits_own_draft_but_not_after_submit()
    {
        var w = await WorldAsync();
        var item = await ItemWithSupplierAsync(w, "可修改群組測試品", null);
        var pr = await PrAsync(w, _a, new PrLine(item, 20, "2027-01-10"));
        var id = pr.GetProperty("id").GetInt64();
        Locked(await ReadAsync(_a, id)).Should().BeFalse("草稿不限群組（T-GR20）");
        var edited = await PutAsync(_a, pr, [], new() { [w.Modules["pr-line"]] = [LineEdit(Lines(w, pr)[0], w.PrLine["數量"], 25)] });
        edited.StatusCode.Should().Be(HttpStatusCode.OK, await edited.Content.ReadAsStringAsync());
        Dec(Lines(w, await ReadAsync(_a, id))[0], w.PrLine["數量"]).Should().Be(25);

        await StatusAsync(w, _a, id, "已送出");
        var before = await ReadAsync(_a, id);
        Locked(before).Should().BeTrue("T-GR20");
        await ShouldBeStateForbidden(await PutAsync(_a, before, new() { [w.Pr["備註"]] = "送出後改備註" }), "已送出");
        await ShouldBeStateForbidden(await PutAsync(_a, before, [], new() { [w.Modules["pr-line"]] = [LineEdit(Lines(w, before)[0], w.PrLine["數量"], 30)] }), "已送出");
        await ShouldBeStateForbidden(await PutAsync(_a, before, [], new()
        {
            [w.Modules["pr-line"]] = [new { values = new Dictionary<string, object> { [w.PrLine["品項"]] = item, [w.PrLine["數量"]] = 1, [w.PrLine["需求日"]] = "2027-01-10" } }]
        }), "已送出");

        var after = await ReadAsync(_admin, id);
        after.GetProperty("rowVersion").GetString().Should().Be(before.GetProperty("rowVersion").GetString());
        Text(after, w.Pr["備註"]).Should().BeNull();
        Lines(w, after).Select(l => Dec(l, w.PrLine["數量"])).Should().Equal(25m);
        Locked(await ReadAsync(_buyer, id)).Should().BeFalse("採購人員在清單裡（T-GR20）");
    }

    /// <summary>T-GR05、T-GR07：採購人員改已送出、已轉採購的單可以；請購人員改自己已轉採購的單 403。</summary>
    [Fact]
    public async Task Buyer_edits_submitted_and_ordered_but_requester_cannot_edit_ordered()
    {
        var w = await WorldAsync();
        var supplier = await PartnerAsync(_admin, "可修改群組供應商", "供應商");
        var other = await PartnerAsync(_admin, "可修改群組供應商二", "供應商");
        var item = await ItemWithSupplierAsync(w, "可修改群組測試品二", supplier);
        var pr = await PrAsync(w, _a, new PrLine(item, 6, "2027-01-10"));
        var id = pr.GetProperty("id").GetInt64();
        await StatusAsync(w, _a, id, "已送出");

        var submitted = await ReadAsync(_buyer, id);
        var res = await PutAsync(_buyer, submitted, [], new() { [w.Modules["pr-line"]] = [LineEdit(Lines(w, submitted)[0], w.PrLine["供應商"], other)] });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        var line = Lines(w, await ReadAsync(_buyer, id))[0];
        (await ConvertAsync(_buyer, id, (line.GetProperty("id").GetInt64(), 6))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await StatusOf(w, id)).Should().Be(w.Options["已轉採購"].GetString(), "系統身分的自動轉移不受限（T-GR12）");
        var ordered = await ReadAsync(_buyer, id);
        res = await PutAsync(_buyer, ordered, new() { [w.Pr["備註"]] = "採購補充說明" });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        await ShouldBeStateForbidden(await PutAsync(_a, await ReadAsync(_a, id), new() { [w.Pr["備註"]] = "請購人員改已轉採購" }), "已轉採購");
        Text(await ReadAsync(_admin, id), w.Pr["備註"]).Should().Be("採購補充說明");
    }

    /// <summary>T-GR06：同時在請購人員與採購人員，改自己已送出的單可以（採購人員在清單裡、範圍全部）。</summary>
    [Fact]
    public async Task Member_of_both_groups_edits_own_submitted_requisition()
    {
        var w = await WorldAsync();
        var both = _app.AsUser(Both);
        var item = await ItemWithSupplierAsync(w, "可修改群組測試品三", null);
        var pr = await PrAsync(w, both, new PrLine(item, 2, "2027-01-10"));
        var id = pr.GetProperty("id").GetInt64();
        await StatusAsync(w, both, id, "已送出");
        var current = await ReadAsync(both, id);
        Locked(current).Should().BeFalse();
        var res = await PutAsync(both, current, new() { [w.Pr["備註"]] = "兩個群組都在" });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>T-GR09、T-GR13（系統管理員）：直接對已送出請購單的明細記錄送更新被擋（明細不能單獨寫，比 403 更早回 404），明細不變；系統管理員可以改表頭。</summary>
    [Fact]
    public async Task Direct_line_update_is_rejected_and_admin_is_not_restricted()
    {
        var w = await WorldAsync();
        var item = await ItemWithSupplierAsync(w, "可修改群組測試品四", null);
        var pr = await PrAsync(w, _a, new PrLine(item, 9, "2027-01-10"));
        var id = pr.GetProperty("id").GetInt64();
        await StatusAsync(w, _a, id, "已送出");
        var line = Lines(w, await ReadAsync(_a, id))[0];
        var direct = await _a.PutAsJsonAsync($"{Base}/records/{line.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object> { [w.PrLine["數量"]] = 99 },
            rowVersion = line.GetProperty("rowVersion").GetString()
        });
        direct.StatusCode.Should().Be(HttpStatusCode.NotFound, "明細模組不能直接讀寫（RecordReadGate），與不存在相同；" + await direct.Content.ReadAsStringAsync());
        Dec(Lines(w, await ReadAsync(_admin, id))[0], w.PrLine["數量"]).Should().Be(9);

        var res = await PutAsync(_admin, await ReadAsync(_admin, id), new() { [w.Pr["備註"]] = "系統管理員補充" });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }
}
