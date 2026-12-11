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

    /// <summary>種類主檔（出廠兩筆）＋單據與明細（明細公式引用表頭匯率）。</summary>
    public static string Package(int formatVersion = 29, string seedModule = "kind") => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "核心一（測試）" } },
          "groups": [],
          "modules": [
            {{Module("kind", "name", Field("code", "text", """{ "required": true }"""), Field("name", "text"), Field("active", "boolean", """{ "defaultValue": true }"""))}},
            {{Module("doc", "no", Field("no", "text"), Field("rate", "decimal", """{ "scale": 4 }"""),
                Field("total", "rollup", """{ "rollup": { "sourceField": "line.doc", "function": "sum", "aggregateField": "line.baseAmt" } }"""))}},
            {{Module("line", "note", Field("doc", "reference", """{ "refTarget": { "kind": "module", "key": "doc" }, "relation": "detail" }"""),
                Field("amount", "decimal"), Field("baseAmt", "formula", """{ "formula": "{amount} * {$parent.rate}", "resultType": "number", "scale": 2 }"""),
                Field("note", "text"))}}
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

    [Fact]
    public async Task T_K7_Seed_into_another_packages_module_is_rejected_at_validation()
    {
        var res = await Import(Package(seedModule: "partner"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("必須是本積木包自己的模組");
    }

    [Fact]
    public async Task App_seed_records_need_format_29()
    {
        var res = await Import(Package(formatVersion: 28).Replace("{$parent.rate}", "1"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("formatVersion 29 才支援");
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
