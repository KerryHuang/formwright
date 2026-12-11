using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s3c1 核心一的套件路徑（第二用途以測試套件證明，不改內建套件）：
/// 應用程式積木包 seedRecords（K-12，驗收 T-K7）、明細公式 {$parent.x} 經開啟與匯出往返（K-03）。
/// </summary>
public class CoreOnePackageTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string AppId = "test-c1";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public CoreOnePackageTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Field(string code, string type, string config = "{}") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}} }""";

    private static string Module(string code, string titleField, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "c1-{{code}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    /// <summary>
    /// 種類主檔（出廠兩筆）＋單據與明細（明細公式引用表頭匯率）＋記事（單據建立時由事件建一筆，
    /// 名稱用取值鏈：先依單據的種類代碼查種類主檔，查不到用常數）。
    /// </summary>
    public static string Package(int formatVersion = 30, string seedModule = "kind") => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "核心一（測試）" } },
          "groups": [],
          "modules": [
            {{Module("kind", "name", Field("code", "text", """{ "required": true }"""), Field("name", "text"), Field("active", "boolean", """{ "defaultValue": true }"""))}},
            {{Module("note", "title", Field("title", "text", """{ "required": true }"""))}},
            {{Module("sum", "title", Field("title", "text"))}},
            {{Module("sumline", "label", Field("sum", "reference", """{ "refTarget": { "kind": "module", "key": "sum" }, "relation": "detail" }"""),
                Field("label", "text"), Field("value", "decimal"))}},
            {{Module("doc", "no", Field("no", "text"), Field("rate", "decimal", """{ "scale": 4 }"""), Field("kindCode", "text"),
                Field("total", "rollup", """{ "rollup": { "sourceField": "line.doc", "function": "sum", "aggregateField": "line.baseAmt" } }"""))}},
            {{Module("line", "note", Field("doc", "reference", """{ "refTarget": { "kind": "module", "key": "doc" }, "relation": "detail" }"""),
                Field("amount", "decimal"), Field("baseAmt", "formula", """{ "formula": "{amount} * {$parent.rate}", "resultType": "number", "scale": 2 }"""),
                Field("note", "text"))}}
          ],
          "events": [
            { "code": "c1-doc-made", "name": { "zh-TW": "單據建立記事" }, "active": true, "source": "doc", "trigger": { "on": "create" },
              "effects": [ { "code": "made", "kind": "create", "target": "note", "set": [
                { "to": "note.title", "chain": [
                  { "lookup": { "module": "kind", "match": [ { "field": "kind.code", "from": { "side": "header", "field": "doc.kindCode" } } ],
                                "value": "kind.name", "active": "kind.active", "asSystem": true } },
                  { "const": "未知種類" } ] } ] } ] },
            { "code": "c1-doc-sum", "name": { "zh-TW": "單據彙整" }, "active": true, "source": "doc", "trigger": { "on": "create" },
              "effects": [ { "code": "sum", "kind": "create", "target": "sum", "set": [ { "to": "sum.title", "const": "彙整" } ],
                "lines": [
                  { "module": "sumline", "skipIfZero": ["sumline.value"],
                    "set": [ { "to": "sumline.label", "const": "匯率" }, { "to": "sumline.value", "from": { "side": "header", "field": "doc.rate" } } ] },
                  { "module": "sumline", "each": "line",
                    "set": [ { "to": "sumline.label", "from": { "side": "line", "field": "line.note" } }, { "to": "sumline.value", "from": { "side": "line", "field": "line.amount" } } ] } ] } ] }
          ],
          "seedRecords": [
            { "module": "{{seedModule}}", "values": { "code": "A", "name": "甲", "active": true } },
            { "module": "{{seedModule}}", "values": { "code": "B", "name": "乙", "active": true } }
          ]
        }
        """;

    private async Task<HttpResponseMessage> Import(string json) =>
        await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    private async Task ImportAndOpen()
    {
        var imported = await Import(Package());
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    private T Db<T>(Func<DynamicDbContext, T> read)
    {
        using var scope = _app.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    private int KindRows() => Db(db =>
    {
        var moduleId = db.Set<Module>().Single(m => m.Key == "c1-kind").Id;
        return db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count(r => r.ModuleId == moduleId && !r.DeleteFlag);
    });

    [Fact]
    public async Task T_K7_App_seed_records_are_created_on_first_open_only()
    {
        await ImportAndOpen();
        KindRows().Should().Be(2);

        (await _admin.PostAsJsonAsync($"{Apps}/{AppId}/close", new { cascade = false })).EnsureSuccessStatusCode();
        (await _admin.PostAsJsonAsync($"{Apps}/{AppId}/reopen", new { })).EnsureSuccessStatusCode();
        KindRows().Should().Be(2, "關閉再開不重建出廠記錄");
    }

    /// <summary>
    /// 審查建議：第二筆出廠記錄不合法時，第一筆雖已在交易內寫入（下一筆的重複判斷要看得到），整個開啟回滾；
    /// 重開不會卡在半套、也不會重建出一筆多的，同樣回 409。
    /// </summary>
    [Fact]
    public async Task T_K7_Seed_failure_rolls_back_the_whole_open_and_retry_is_clean()
    {
        var imported = await Import(Package().Replace("""{ "code": "B", "name": "乙", "active": true }""", """{ "name": "乙", "active": true }"""));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
            var body = await opened.Content.ReadAsStringAsync();
            opened.StatusCode.Should().Be(HttpStatusCode.Conflict, $"第 {attempt} 次：{body}");
            body.Should().Contain("出廠記錄「kind」第 2 筆");
            Db(db => db.Set<App>().Any(a => a.Key == AppId)).Should().BeFalse("整個開啟回滾");
            Db(db => db.Set<Module>().Any(m => m.Key == "c1-kind")).Should().BeFalse("第一筆出廠記錄與模組一起回滾");
        }
    }

    [Fact]
    public async Task T_K7_Seed_into_another_packages_module_is_rejected_at_validation()
    {
        var res = await Import(Package(seedModule: "partner"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("必須是本積木包自己的模組");
    }

    [Fact]
    public async Task App_seed_records_need_format_30()
    {
        var res = await Import(Package(formatVersion: 29).Replace("{$parent.rate}", "1"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("formatVersion 30 才支援");
    }

    private List<string> NoteTitles() => Db(db =>
    {
        var moduleId = db.Set<Module>().Single(m => m.Key == "c1-note").Id;
        return db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Where(r => r.ModuleId == moduleId && !r.DeleteFlag)
            .OrderBy(r => r.Id).Select(r => r.Title).ToList();
    });

    private async Task CreateDoc(string? kindCode)
    {
        var (no, kind) = Db(db =>
        {
            var doc = db.Set<Module>().Single(m => m.Key == "c1-doc").Id;
            var blocks = db.Set<Block>().Where(b => b.ModuleId == doc).Select(b => b.Id).ToList();
            var fields = db.Set<Field>().AsNoTracking().Where(f => blocks.Contains(f.BlockId) && f.Type == FieldType.Text).OrderBy(f => f.Id).ToList();
            return (fields[0].Key, fields[1].Key);
        });
        var values = new Dictionary<string, object?> { [no] = "D1" };
        if (kindCode is not null) values[kind] = kindCode;
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/c1-doc/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task K02_Chain_with_lookup_runs_from_a_package_and_exports_back()
    {
        await ImportAndOpen();
        await CreateDoc("B");
        await CreateDoc("Z");
        NoteTitles().Should().Equal("乙", "未知種類");

        var res = await _admin.GetAsync($"{Apps}/{AppId}/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var set = JsonNode.Parse(await res.Content.ReadAsStringAsync())!["events"]!.AsArray().Single(e => (string?)e!["code"] == "c1-doc-made")!["effects"]![0]!["set"]![0]!;
        set["chain"]![0]!["lookup"]!["match"]![0]!["from"]!["field"]!.GetValue<string>().Should().Be("doc.kindCode");
        set["chain"]![0]!["lookup"]!["active"]!.GetValue<string>().Should().Be("kind.active");
        set["chain"]![1]!["const"]!.GetValue<string>().Should().Be("未知種類");
    }

    [Fact]
    public async Task K01_Lines_run_from_a_package_and_export_back()
    {
        await ImportAndOpen();
        var (docKeys, lineKeys) = Db(db =>
        {
            List<Field> Fields(string module)
            {
                var id = db.Set<Module>().Single(m => m.Key == module).Id;
                var blocks = db.Set<Block>().Where(b => b.ModuleId == id).Select(b => b.Id).ToList();
                return db.Set<Field>().AsNoTracking().Where(f => blocks.Contains(f.BlockId)).OrderBy(f => f.Id).ToList();
            }
            return (Fields("c1-doc"), Fields("c1-line"));
        });
        string Key(List<Field> fields, FieldType type) => fields.First(f => f.Type == type).Key;
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/c1-doc/records", new
        {
            values = new Dictionary<string, object> { [Key(docKeys, FieldType.Text)] = "D1", [Key(docKeys, FieldType.Decimal)] = 0 },
            details = new Dictionary<string, object[]>
            {
                ["c1-line"] = [new { values = new Dictionary<string, object> { [Key(lineKeys, FieldType.Decimal)] = 3, [Key(lineKeys, FieldType.Text)] = "甲" } },
                               new { values = new Dictionary<string, object> { [Key(lineKeys, FieldType.Decimal)] = 4, [Key(lineKeys, FieldType.Text)] = "乙" } }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var labels = Db(db =>
        {
            var sum = db.Set<Module>().Single(m => m.Key == "c1-sum").Id;
            var line = db.Set<Module>().Single(m => m.Key == "c1-sumline").Id;
            return (db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count(r => r.ModuleId == sum && !r.DeleteFlag),
                db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Where(r => r.ModuleId == line && !r.DeleteFlag).OrderBy(r => r.Id).Select(r => r.Title).ToList());
        });
        labels.Item1.Should().Be(1);
        labels.Item2.Should().Equal("甲", "乙");   // 匯率 0 的固定列跳過

        var exported = JsonNode.Parse(await (await _admin.GetAsync($"{Apps}/{AppId}/export")).Content.ReadAsStringAsync())!;
        var lines = exported["events"]!.AsArray().Single(e => (string?)e!["code"] == "c1-doc-sum")!["effects"]![0]!["lines"]!.AsArray();
        lines.Should().HaveCount(2);
        lines[0]!["skipIfZero"]![0]!.GetValue<string>().Should().Be("sumline.value");
        lines[1]!["each"]!.GetValue<string>().Should().Be("line");
    }

    [Fact]
    public async Task K03_Parent_formula_survives_open_and_export()
    {
        await ImportAndOpen();
        var (rateId, formula) = Db(db =>
        {
            var doc = db.Set<Module>().Single(m => m.Key == "c1-doc").Id;
            var line = db.Set<Module>().Single(m => m.Key == "c1-line").Id;
            var docBlocks = db.Set<Block>().Where(b => b.ModuleId == doc).Select(b => b.Id).ToList();
            var lineBlocks = db.Set<Block>().Where(b => b.ModuleId == line).Select(b => b.Id).ToList();
            var rate = db.Set<Field>().AsNoTracking().Single(f => docBlocks.Contains(f.BlockId) && f.Type == FieldType.Decimal).Id;
            return (rate, db.Set<Field>().AsNoTracking().Single(f => lineBlocks.Contains(f.BlockId) && f.Type == FieldType.Formula).Config.Formula);
        });
        formula.Should().EndWith($"* {{$parent.{rateId}}}", "套件代號換成表頭欄位 Id");

        var res = await _admin.GetAsync($"{Apps}/{AppId}/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var exported = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
        var baseAmt = exported["modules"]!.AsArray().Single(m => (string?)m!["code"] == "line")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "baseAmt")!;
        ((string?)baseAmt["config"]!["formula"]).Should().Be("{amount} * {$parent.rate}");
    }
}
