using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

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
}
