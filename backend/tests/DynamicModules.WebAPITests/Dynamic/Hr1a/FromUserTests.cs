using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1a;

/// <summary>
/// T-HR07 fromUser 跟隨與快照（HRM 設計 §7.2，H-05）：模組 A 的部門欄位 follow 使用者欄位、模組 B 的 snapshot；
/// 調動 sales01 後 A 那筆跟著變、歷程記「依組織異動更新」（orgSync）、手改 A 的部門回 400；B 那筆不變。
/// 關閉的應用程式不更新，重新開啟時整批調和（T-03）。格式 27 帶 fromUser 整份拒絕（fromUser 是格式 28）。
/// 雙跑：同步寫回與索引走 repository。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class FromUserTests : IDisposable
{
    private const string Apps = Base + "/apps", AppId = "t07-org";
    private const string Follow = "t07-follow", Snap = "t07-snap";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public FromUserTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Package(int formatVersion = 28) => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": {
            "id": "{{AppId}}", "kind": "template", "version": "1.0.0", "name": { "zh-TW": "帶入部門測試" },
            "requires": { "apps": [], "entities": ["department"], "masters": [] }
          },
          "groups": [ { "code": "staff", "name": { "zh-TW": "帶入部門測試人員" } } ],
          "modules": [
            {{Module("follow", Follow, "follow")}},
            {{Module("snap", Snap, "snapshot")}}
          ]
        }
        """;

    private static string Module(string code, string key, string mode) => $$"""
        { "code": "{{code}}", "key": "{{key}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "title",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
            { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
            { "code": "who", "type": "user", "label": { "zh-TW": "人員" }, "config": {} },
            { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" },
              "config": { "refTarget": { "kind": "entity", "key": "department" }, "fromUser": { "field": "who", "mode": "{{mode}}" } } }
          ] } ],
          "permissions": [ { "group": "staff", "scope": "all",
            "privileges": { "read": true, "add": true, "edit": true, "delete": true, "printExport": false, "pricing": false, "approve": false } } ] }
        """;

    private static async Task Expect(HttpResponseMessage res, HttpStatusCode status) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

    private async Task<long> DeptAsync(string code)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/departments", new
        {
            code, name = new Dictionary<string, string> { ["zh-TW"] = code }, parentId = (long?)null, managerUserId = (string?)null, sortOrder = 0, active = true,
        });
        await Expect(res, HttpStatusCode.Created);
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task MoveAsync(string user, long dept) =>
        await Expect(await _admin.PutAsJsonAsync($"{Base}/admin/users/{user}/department", new { departmentId = dept }), HttpStatusCode.OK);

    private async Task<long> CreateAsync(string module, Dictionary<string, object> values)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values });
        await Expect(res, HttpStatusCode.Created);
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<JsonElement> RecordAsync(long id) => await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"));

    private static string? DeptOf(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null
            ? (v.ValueKind == JsonValueKind.Number ? v.GetInt64().ToString() : v.GetString()) : null;

    private async Task OpenAsync()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package(), Encoding.UTF8, "application/json"));
        await Expect(imported, HttpStatusCode.Created);
        await Expect(await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open",
            new { groupMap = new Dictionary<string, object> { ["staff"] = new { mode = "create" } } }), HttpStatusCode.Created);
    }

    [Fact]
    public async Task THR07_Format27WithFromUser_Rejected()
    {
        var res = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package(27), Encoding.UTF8, "application/json"));
        await Expect(res, HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("fromUser");
    }

    [Fact]
    public async Task THR07_FollowTracksTransfer_SnapshotKeeps_FollowReadOnly_ReopenReconciles()
    {
        var sales = await DeptAsync("t07-sales");
        var marketing = await DeptAsync("t07-marketing");
        await MoveAsync("sales01", sales);
        await OpenAsync();
        var keys = await FieldsByLabel(_admin, Follow);
        var (title, who, dept) = (keys["標題"], keys["人員"], keys["部門"]);
        var snapKeys = await FieldsByLabel(_admin, Snap);

        // 建立時兩邊都帶出業務部；follow 不能手填別的部門
        var a = await CreateAsync(Follow, new() { [title] = "A", [who] = "sales01" });
        var b = await CreateAsync(Snap, new() { [snapKeys["標題"]] = "B", [snapKeys["人員"]] = "sales01" });
        DeptOf(await RecordAsync(a), dept).Should().Be(sales.ToString());
        DeptOf(await RecordAsync(b), snapKeys["部門"]).Should().Be(sales.ToString());
        await Expect(await _admin.PostAsJsonAsync($"{Base}/modules/{Follow}/records",
            new { values = new Dictionary<string, object> { [title] = "A2", [who] = "sales01", [dept] = marketing.ToString() } }), HttpStatusCode.BadRequest);
        // 依據空白時 follow 欄位可手填
        var manual = await CreateAsync(Follow, new() { [title] = "手填", [dept] = marketing.ToString() });
        DeptOf(await RecordAsync(manual), dept).Should().Be(marketing.ToString());

        // 調到行銷部：A 跟著變、歷程記 orgSync；B 不變
        await MoveAsync("sales01", marketing);
        var aRec = await RecordAsync(a);
        DeptOf(aRec, dept).Should().Be(marketing.ToString());
        (await _admin.GetStringAsync($"{Base}/records/{a}/history")).Should().Contain("\"orgSync\"");
        DeptOf(await RecordAsync(b), snapKeys["部門"]).Should().Be(sales.ToString());
        DeptOf(await RecordAsync(manual), dept).Should().Be(marketing.ToString(), "依據空白的不跟著調動");

        // 手改 A 的部門回 400；只改標題照常存，部門維持行銷部
        await Expect(await _admin.PutAsJsonAsync($"{Base}/records/{a}", new
        {
            values = new Dictionary<string, object> { [dept] = sales.ToString() }, rowVersion = aRec.GetProperty("rowVersion").GetString(),
        }), HttpStatusCode.BadRequest);
        await Expect(await _admin.PutAsJsonAsync($"{Base}/records/{a}", new
        {
            values = new Dictionary<string, object> { [title] = "A 改", [dept] = marketing.ToString() }, rowVersion = aRec.GetProperty("rowVersion").GetString(),
        }), HttpStatusCode.OK);
        DeptOf(await RecordAsync(a), dept).Should().Be(marketing.ToString());

        // 關閉期間的調動不寫入；重新開啟時整批調和
        await Expect(await _admin.PostAsync($"{Apps}/{AppId}/close", null), HttpStatusCode.OK);
        await MoveAsync("sales01", sales);
        DeptOf(await RecordAsync(a), dept).Should().Be(marketing.ToString(), "Closed 模組不寫入（T-03）");
        await Expect(await _admin.PostAsync($"{Apps}/{AppId}/reopen", null), HttpStatusCode.OK);
        DeptOf(await RecordAsync(a), dept).Should().Be(sales.ToString());
        DeptOf(await RecordAsync(b), snapKeys["部門"]).Should().Be(sales.ToString());
    }
}
