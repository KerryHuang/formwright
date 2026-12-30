using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>T-V29：誰看得到、誰能還原（階段 5 設計 §8.3 的回應表）。</summary>
[Trait("Category", "Postgres")]
public class RestoreAccessTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly RestoreRig _rig = new(app);

    /// <summary>（清單, 預覽, 還原）三支的狀態碼與內文。</summary>
    private async Task<(HttpStatusCode List, HttpStatusCode Preview, HttpStatusCode Restore, string Body)> AsAsync(string user, string moduleKey, long batchId)
    {
        var client = app.AsUser(user);
        var list = await client.GetAsync(RestoreRig.Bin(moduleKey));
        var preview = await client.GetAsync($"{Base}/deleted-batches/{batchId}");
        var restore = await client.PostAsJsonAsync($"{Base}/deleted-batches/{batchId}/restore", new { rowVersion = "x" });
        return (list.StatusCode, preview.StatusCode, restore.StatusCode, Message(await preview.Content.ReadAsStringAsync()) + "|" + Message(await restore.Content.ReadAsStringAsync()));
    }

    private static string Message(string body) =>
        System.Text.Json.JsonDocument.Parse(body).RootElement.TryGetProperty("message", out var m) ? m.GetString()! : "";

    [Fact]
    public async Task T_V29_權限與範圍決定403與404_404和不存在的編號相同()
    {
        var m = await _rig.ModuleAsync();
        await _rig.OpenAsync(m);
        var id = await _rig.AddAsync(m, "甲");
        await _rig.DeleteAsync(id);
        var batch = _rig.Batch(id);
        var missing = await AsAsync("admin", m.Key, 99999999);
        missing.Preview.Should().Be(HttpStatusCode.NotFound);
        missing.Restore.Should().Be(HttpStatusCode.NotFound);

        // 讀取範圍內看得到、沒有刪除權限 → 403
        await _rig.PermissionsAsync(m.Key, [("sales", RestoreRig.Priv(), "all")]);
        var reader = await AsAsync("sales03", m.Key, batch.Id);
        (reader.List, reader.Preview, reader.Restore).Should().Be((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden));

        // 讀取範圍外、沒有刪除權限 → 404
        await _rig.PermissionsAsync(m.Key, [("sales", RestoreRig.Priv(), "own")]);
        var outside = await AsAsync("sales03", m.Key, batch.Id);
        (outside.List, outside.Preview, outside.Restore).Should().Be((HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.NotFound));
        outside.Body.Should().Be(missing.Body);

        // 有刪除權限、不在刪除範圍 → 不列出，直接打 404
        await _rig.PermissionsAsync(m.Key, [("sales", RestoreRig.Priv(delete: true), "own")]);
        var deleter = await AsAsync("sales03", m.Key, batch.Id);
        (deleter.List, deleter.Preview, deleter.Restore).Should().Be((HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.NotFound));
        deleter.Body.Should().Be(missing.Body);
        (await _rig.BinAsync(m.Key, app.AsUser("sales03"))).GetProperty("totalCount").GetInt32().Should().Be(0);

        // 在刪除範圍內 → 看得到也能還原
        await _rig.PermissionsAsync(m.Key, [("sales", RestoreRig.Priv(delete: true), "all")]);
        (await _rig.BinAsync(m.Key, app.AsUser("sales03"))).GetProperty("totalCount").GetInt32().Should().Be(1);
        await _rig.RestoreOkAsync(id, app.AsUser("sales03"));
    }

    /// <summary>標題欄位看不到時清單不給標題（畫面改顯示記錄編號），預覽也不帶那個值。畫面不讓標題設隱藏，舊資料或套件仍可能有，直接寫庫。</summary>
    [Fact]
    public async Task 看不到標題欄位的人_清單與預覽都不帶標題()
    {
        var m = await _rig.ModuleAsync();
        await _rig.OpenAsync(m);
        var id = await _rig.AddAsync(m, "機密名稱");
        await _rig.DeleteAsync(id);
        await _rig.PermissionsAsync(m.Key, [("sales", RestoreRig.Priv(delete: true), "all")]);
        var group = await _rig.GroupAsync("sales");
        _rig.Change(db => db.Set<FieldPermission>().Add(new FieldPermission { FieldId = long.Parse(m.Title[2..]), GroupId = group, Access = FieldAccess.Hidden }));
        var sales = app.AsUser("sales03");

        var list = await sales.GetStringAsync(RestoreRig.Bin(m.Key));
        var preview = await sales.GetStringAsync($"{Base}/deleted-batches/{_rig.Batch(id).Id}");

        list.Should().Contain($"\"recordId\":{id}").And.NotContain("機密名稱");
        preview.Should().NotContain("機密名稱");
    }

    /// <summary>§8.3：缺少的參照目標看不到時只說「有一筆你沒有權限查看的資料」，不帶標題與編號。</summary>
    [Fact]
    public async Task 缺少的參照目標看不到時不帶標題()
    {
        var (customer, contact) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(contact, customer, "restrict");
        await _rig.OpenAsync(customer, contact);
        var c = await _rig.AddAsync(customer, "機密客戶");
        var p = await _rig.AddAsync(contact, "聯絡人", (by.Key, c));
        await _rig.DeleteAsync(p);
        await _rig.DeleteAsync(c);
        await _rig.PermissionsAsync(customer.Key, []);

        var res = await _rig.RestoreAsync(p, app.AsUser("sales01"));

        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().NotContain("機密客戶").And.Contain("你沒有權限查看的資料");
        var json = await JsonOf(res);
        json.GetProperty("missing").GetArrayLength().Should().Be(0);
        json.GetProperty("hiddenMissing").GetInt32().Should().Be(1);
    }

    /// <summary>目標看得到、只是沒有標題（舊資料標題空白，或標題欄位設了隱藏）：照樣說要先還原哪一筆，用記錄編號代替標題。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 缺少的參照目標看得到但沒有標題_用記錄編號(bool blank)
    {
        var (customer, contact) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(contact, customer, "restrict");
        await _rig.OpenAsync(customer, contact);
        var c = await _rig.AddAsync(customer, "機密客戶");
        var p = await _rig.AddAsync(contact, "聯絡人", (by.Key, c));
        await _rig.DeleteAsync(p);
        await _rig.DeleteAsync(c);
        var group = await _rig.GroupAsync("sales");
        _rig.Change(db =>
        {
            if (blank) db.Set<Record>().Single(r => r.Id == c).Title = "";
            else db.Set<FieldPermission>().Add(new FieldPermission { FieldId = long.Parse(customer.Title[2..]), GroupId = group, Access = FieldAccess.Hidden });
        });

        var res = await _rig.RestoreAsync(p, app.AsUser(blank ? "admin" : "sales01"));

        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var json = await JsonOf(res);
        json.GetRawText().Should().NotContain("機密客戶");
        json.GetProperty("message").GetString().Should().Be($"「欄位」指向的「記錄 #{c}」已刪除，請先還原它");
        var row = json.GetProperty("missing").EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("targetId").GetInt64().Should().Be(c);
        (row.TryGetProperty("targetTitle", out var title) && title.ValueKind != System.Text.Json.JsonValueKind.Null).Should().BeFalse("畫面自己顯示記錄編號");
        json.GetProperty("hiddenMissing").GetInt32().Should().Be(0);
    }

    /// <summary>
    /// 單據三列明細：三列的「品項」是甲、甲、乙，第一列的「替代品」也是甲；單據與兩個品項都已刪除。
    /// 回傳兩個欄位與兩個品項的編號。
    /// </summary>
    private async Task<(RestoreRig.Mod Item, long Doc, long Main, long Spare, long A, long B)> SharedTargetsAsync()
    {
        var (item, head, line) = (await _rig.ModuleAsync(), await _rig.ModuleAsync(), await _rig.ModuleAsync());
        await _rig.RefAsync(line, head, detail: true);
        var (main, spare) = (await _rig.RefAsync(line, item, "restrict"), await _rig.RefAsync(line, item, "restrict"));
        await _rig.OpenAsync(item, line, head);
        var (a, b) = (await _rig.AddAsync(item, "機密甲"), await _rig.AddAsync(item, "機密乙"));
        object Row(long target, long? other = null) => new { values = new Dictionary<string, object?> { [line.Title] = "列", [main.Key] = target, [spare.Key] = other } };
        var res = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/{head.Key}/records", new
        {
            values = new Dictionary<string, object> { [head.Title] = "單" },
            details = new Dictionary<string, object[]> { [line.Key] = [Row(a, a), Row(a), Row(b)] }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var doc = (await JsonOf(res)).GetProperty("id").GetInt64();
        await _rig.DeleteAsync(doc);
        await _rig.DeleteAsync(a);
        await _rig.DeleteAsync(b);
        return (item, doc, main.Id, spare.Id, a, b);
    }

    private async Task<(long[] Listed, int Total, int Hidden)> MissingAsync(long doc, string user)
    {
        var res = await _rig.RestoreAsync(doc, app.AsUser(user));
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        var json = await JsonOf(res);
        return (json.GetProperty("missing").EnumerateArray().Select(m => m.GetProperty("targetId").GetInt64()).ToArray(),
            json.GetProperty("missingTotal").GetInt32(), json.GetProperty("hiddenMissing").GetInt32());
    }

    /// <summary>看得到的依（欄位, 目標）算一筆：品項甲、替代品甲、品項乙，不是四筆。</summary>
    [Fact]
    public async Task 多列指向同一筆_看得到時只列一次()
    {
        var s = await SharedTargetsAsync();

        var (listed, total, hidden) = await MissingAsync(s.Doc, "admin");

        listed.Should().BeEquivalentTo([s.A, s.A, s.B]);
        (total, hidden).Should().Be((3, 0));
    }

    /// <summary>看不到的依目標算一筆：只有甲、乙兩筆，也不透露有幾列、幾個欄位指向它。</summary>
    [Fact]
    public async Task 多列指向同一筆_看不到時只算一筆()
    {
        var s = await SharedTargetsAsync();
        await _rig.PermissionsAsync(s.Item.Key, []);

        var (listed, total, hidden) = await MissingAsync(s.Doc, "sales01");

        listed.Should().BeEmpty();
        (total, hidden).Should().Be((2, 2));
    }

    /// <summary>同一筆目標從「替代品」看得到、「品項」欄位看不到：已經列出來了，不再算進看不到的。</summary>
    [Fact]
    public async Task 多列指向同一筆_已列出的不再算進看不到的()
    {
        var s = await SharedTargetsAsync();
        var group = await _rig.GroupAsync("sales");
        _rig.Change(db => db.Set<FieldPermission>().Add(new FieldPermission { FieldId = s.Main, GroupId = group, Access = FieldAccess.Hidden }));

        var (listed, total, hidden) = await MissingAsync(s.Doc, "sales01");

        listed.Should().Equal(s.A);
        (total, hidden).Should().Be((2, 1), "看不到的只剩乙");
    }
}
