using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #509 出廠記錄的參照欄位依同積木包唯一欄位找記錄（套件格式 33）。第二用途（鐵則 3）以測試套件證明：
/// 分類樹的子分類指父分類（內建套件沒有適合的出廠樹狀資料，會計的過帳設定是第一用途，見 AccountingPackageTests）。
/// 驗證（400）的各分支在 ApplicationTests 的 AppFormat33Tests。
/// 開啟時依欄位值查記錄（RecordRepository.ListWhereValuesInAsync）在交易內執行，列入 PostgreSQL 雙跑集。
/// </summary>
[Trait("Category", "Postgres")]
public class SeedReferenceTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string AppId = "test-seedref";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public SeedReferenceTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    /// <summary>分類：代號（唯一）、別名（唯一）、名稱、上層分類。出廠三層：根 → 子 → 孫，孫以別名指父。</summary>
    private static string Package(string seeds = Seeds) => $$"""
        {
          "format": "formwright-app", "formatVersion": 33,
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "出廠參照（測試）" } },
          "groups": [],
          "modules": [
            { "code": "cat", "key": "sr-cat", "name": { "zh-TW": "分類" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "code", "type": "text", "label": { "zh-TW": "代號" }, "config": { "required": true } },
                { "code": "alias", "type": "text", "label": { "zh-TW": "別名" }, "config": {} },
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": {} },
                { "code": "parent", "type": "reference", "label": { "zh-TW": "上層分類" }, "config": { "refTarget": { "kind": "module", "key": "cat" } } }
              ] } ] }
          ],
          "checks": [
            { "code": "sr-cat-code-unique", "name": { "zh-TW": "代號不重複" }, "active": true, "module": "cat", "groupBy": ["cat.code"],
              "function": "count", "field": null, "where": null, "assert": { "op": "lte", "limit": { "const": 1 } }, "message": { "zh-TW": "代號重複" } },
            { "code": "sr-cat-alias-unique", "name": { "zh-TW": "別名不重複" }, "active": true, "module": "cat", "groupBy": ["cat.alias"],
              "function": "count", "field": null, "where": null, "assert": { "op": "lte", "limit": { "const": 1 } }, "message": { "zh-TW": "別名重複" } }
          ],
          "seedRecords": [ {{seeds}} ]
        }
        """;

    private const string Seeds = """
        { "module": "cat", "values": { "code": "A", "alias": "root", "name": "根" } },
        { "module": "cat", "values": { "code": "B", "alias": "mid", "name": "子", "parent": { "by": "code", "value": "A" } } },
        { "module": "cat", "values": { "code": "C", "alias": "leaf", "name": "孫", "parent": { "by": "alias", "value": "mid" } } }
        """;

    private async Task<HttpResponseMessage> Import(string json) =>
        await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    private async Task<HttpResponseMessage> Open(params string[] excludeFields) =>
        await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>(), excludeFields });

    private T Db<T>(Func<DynamicDbContext, T> read)
    {
        using var scope = _app.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    /// <summary>分類記錄：標題（名稱）→ 上層分類的記錄 Id（沒有值是 null）。</summary>
    private Dictionary<string, long?> Tree() => Db(db =>
    {
        var module = db.Set<Module>().Single(m => m.Key == "sr-cat").Id;
        var blocks = db.Set<Block>().Where(b => b.ModuleId == module).Select(b => b.Id).ToList();
        var parent = db.Set<Field>().AsNoTracking().SingleOrDefault(f => blocks.Contains(f.BlockId) && f.Type == FieldType.Reference)?.Key ?? "-";
        return db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Where(r => r.ModuleId == module && !r.DeleteFlag)
            .OrderBy(r => r.Id).ToList()
            .ToDictionary(r => r.Title!, r => System.Text.Json.JsonDocument.Parse(r.ValuesJson).RootElement.TryGetProperty(parent, out var v)
                && v.ValueKind != System.Text.Json.JsonValueKind.Null ? long.Parse(v.ToString()) : (long?)null);
    });

    private long IdOf(string title) => Db(db =>
    {
        var module = db.Set<Module>().Single(m => m.Key == "sr-cat").Id;
        return db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.ModuleId == module && r.Title == title).Id;
    });

    [Fact]
    public async Task Category_tree_children_point_to_their_parents_after_open()
    {
        var imported = await Import(Package());
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await Open();
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());

        var tree = Tree();
        tree.Keys.Should().Equal("根", "子", "孫");
        tree["根"].Should().BeNull();
        tree["子"].Should().Be(IdOf("根"), "依代號 A 找到根");
        tree["孫"].Should().Be(IdOf("子"), "依別名 mid 找到子");
    }

    /// <summary>
    /// 安裝時找不到（開啟時排除了 by 指的欄位，前面那筆沒寫進這個值）：整個開啟 409、回滾，不留半套也不留空參照；
    /// 再開一次同樣 409。
    /// </summary>
    [Fact]
    public async Task Unresolvable_reference_at_open_fails_and_rolls_back_everything()
    {
        var imported = await Import(Package());
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var opened = await Open("cat.alias");
            var body = await opened.Content.ReadAsStringAsync();
            opened.StatusCode.Should().Be(HttpStatusCode.Conflict, $"第 {attempt} 次：{body}");
            body.Should().Contain("出廠記錄「cat」第 3 筆的 parent").And.Contain("找不到 alias 為「mid」的記錄");
            Db(db => db.Set<App>().Any(a => a.Key == AppId)).Should().BeFalse("整個開啟回滾");
            Db(db => db.Set<Module>().Any(m => m.Key == "sr-cat")).Should().BeFalse("前兩筆出廠記錄與模組一起回滾");
        }
    }

    /// <summary>
    /// 安裝時比對到兩筆以上（出廠記錄自己重複了代號，唯一檢查要到全部建完才跑）：不猜哪一筆，整個開啟 409、回滾。
    /// </summary>
    [Fact]
    public async Task Ambiguous_reference_at_open_fails_and_rolls_back_everything()
    {
        var imported = await Import(Package("""
            { "module": "cat", "values": { "code": "A", "alias": "a1", "name": "根" } },
            { "module": "cat", "values": { "code": "A", "alias": "a2", "name": "另一個根" } },
            { "module": "cat", "values": { "code": "B", "alias": "b", "name": "子", "parent": { "by": "code", "value": "A" } } }
            """));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());

        var opened = await Open();
        var body = await opened.Content.ReadAsStringAsync();
        opened.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("出廠記錄「cat」第 3 筆的 parent").And.Contain("找不到 code 為「A」的記錄");
        Db(db => db.Set<App>().Any(a => a.Key == AppId)).Should().BeFalse("整個開啟回滾");
        Db(db => db.Set<Module>().Any(m => m.Key == "sr-cat")).Should().BeFalse("前兩筆出廠記錄與模組一起回滾");
    }

    [Fact]
    public async Task Excluding_the_reference_field_itself_skips_it_like_other_fields()
    {
        (await Import(Package())).StatusCode.Should().Be(HttpStatusCode.Created);
        var opened = await Open("cat.parent");
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        var tree = Tree();
        tree.Should().HaveCount(3, "上層分類沒有開，三筆照建");
        tree.Values.Should().OnlyContain(parent => parent == null, "不寫參照");
    }

    [Fact]
    public async Task Out_of_order_reference_is_rejected_at_import()
    {
        var res = await Import(Package("""
            { "module": "cat", "values": { "code": "B", "name": "子", "parent": { "by": "code", "value": "A" } } },
            { "module": "cat", "values": { "code": "A", "name": "根" } }
            """));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("seedRecords[0].values.parent").And.Contain("第 2 筆").And.Contain("排在本筆（第 1 筆）之前");
    }

    /// <summary>審查必修：seedRecords 項目不是物件時回 400，不是 500（32 與 33 都一樣）。</summary>
    [Theory]
    [InlineData(32, "1")]
    [InlineData(32, "[]")]
    [InlineData(33, "\"x\"")]
    public async Task Non_object_seed_item_is_a_400_not_a_500(int format, string item)
    {
        var res = await Import(Package(Seeds + ", " + item).Replace("\"formatVersion\": 33", $"\"formatVersion\": {format}"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Reference_seed_needs_format_33()
    {
        var res = await Import(Package().Replace("\"formatVersion\": 33", "\"formatVersion\": 32"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("formatVersion 33 才支援");
    }
}
