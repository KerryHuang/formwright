using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// hr0 r2 必修 5：公式的文字常值（"…"）裡的大括號不是欄位引用——匯出改代號、匯入檢查、循環引用都不能把它當欄位。
/// </summary>
public sealed class FormulaTextLiteralRefsTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public FormulaTextLiteralRefsTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task Braces_inside_text_literals_survive_export_and_import()
    {
        var key = await CreateModule(_admin);
        var num = await AddField(_admin, key, "decimal");
        // 數字形式的文字常值用自己的欄位 Id：當成引用就會變成自我循環或匯出時被改寫
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"));
        var blockId = module.GetProperty("blocks")[0].GetProperty("id").GetInt64();
        var formula = $"IF(\"{{tag}}\" = \"{{tag}}\", 1, 0) + IF(\"{{{num.Id}}}\" = \"x\", 0, {{{num.Id}}})";
        var added = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/fields", new
        {
            blockId, type = "formula", label = new Dictionary<string, string> { ["zh-TW"] = "結果" }, config = new { formula, resultType = "number" }
        });
        added.StatusCode.Should().Be(HttpStatusCode.Created, await added.Content.ReadAsStringAsync());

        var exported = await _admin.GetAsync($"{Base}/modules/{key}/export-template");
        exported.StatusCode.Should().Be(HttpStatusCode.OK, await exported.Content.ReadAsStringAsync());
        var pkg = JsonNode.Parse(await exported.Content.ReadAsStringAsync())!.AsObject();
        var formulas = pkg["modules"]!.AsArray().SelectMany(m => m!["blocks"]!.AsArray()).SelectMany(b => b!["fields"]!.AsArray())
            .Select(f => f!["config"]?["formula"]?.GetValue<string>()).Where(f => f is not null).ToList();
        var exportedFormula = formulas.Should().ContainSingle().Subject!;
        exportedFormula.Should().StartWith("IF(\"{tag}\" = \"{tag}\", 1, 0) + IF(\"{" + num.Id + "}\" = \"x\", 0, {")
            .And.NotEndWith("{" + num.Id + "})", "引號外的欄位引用要換成代號");

        pkg["key"] = "text-literal-copy";
        var imported = await _admin.PostAsync($"{Base}/templates/import", new StringContent(pkg.ToJsonString(), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var modules = pkg["modules"]!.AsArray().Select(m => new { code = m!["code"]!.GetValue<string>(), key = m["key"]!.GetValue<string>() + "-2" }).ToList();
        var inst = await _admin.PostAsJsonAsync($"{Base}/templates/text-literal-copy/instantiate", new { modules });
        inst.StatusCode.Should().Be(HttpStatusCode.Created, await inst.Content.ReadAsStringAsync());
    }
}
