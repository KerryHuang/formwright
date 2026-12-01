using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>#190：匯出範本時缺繁中的名稱照 #128 的做法補值，匯出的檔案匯得回去，警告列出是哪些。</summary>
public sealed class TemplateExportNameFillApiTests : IDisposable
{
    private const string Key = "ghi-chu";
    private const string Export = $"{Base}/modules/{Key}/export-template";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public TemplateExportNameFillApiTests() => _admin = _app.AsUser("admin");

    public void Dispose() => _app.Dispose();

    private static Dictionary<string, string> Vi(string t) => new() { ["vi"] = t };

    /// <summary>必填語系改成越南文後，建只有越南文名稱的模組與欄位。</summary>
    private async Task VietnameseOnlyModuleAsync()
    {
        (await _admin.PutAsJsonAsync($"{Base}/system/policies/locale.requiredText", new { value = new[] { "vi" } })).EnsureSuccessStatusCode();
        var module = await _admin.PostAsJsonAsync($"{Base}/modules", new { key = Key, name = Vi("Ghi chú") });
        module.StatusCode.Should().Be(HttpStatusCode.Created, await module.Content.ReadAsStringAsync());
        var block = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Key}"))).GetProperty("blocks")[0].GetProperty("id").GetInt64();
        var field = await _admin.PostAsJsonAsync($"{Base}/modules/{Key}/fields",
            new { blockId = block, type = "text", label = Vi("Mã"), config = new { } });
        field.StatusCode.Should().Be(HttpStatusCode.Created, await field.Content.ReadAsStringAsync());
    }

    private async Task<(HttpResponseMessage Response, string Body)> ExportAsync()
    {
        var res = await _admin.GetAsync(Export);
        return (res, await res.Content.ReadAsStringAsync());
    }

    private void Db(Action<DynamicDbContext> change)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        change(db);
        db.SaveForTests();
    }

    [Fact]
    public async Task VietnameseOnlyNames_ExportedTemplate_ImportsBack()
    {
        await VietnameseOnlyModuleAsync();
        var (res, json) = await ExportAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, json);

        using var other = new TestApp();
        var imported = await other.AsUser("admin").PostAsync($"{Base}/templates/import",
            new StringContent(json, Encoding.UTF8, "application/json"));

        imported.IsSuccessStatusCode.Should().BeTrue(await imported.Content.ReadAsStringAsync() + json);
        var package = JsonDocument.Parse(json).RootElement;
        package.GetProperty("name").GetProperty("zh-TW").GetString().Should().Be("Ghi chú");
        package.GetProperty("name").GetProperty("vi").GetString().Should().Be("Ghi chú");
    }

    [Fact]
    public async Task Warnings_ListFilledNames_InFileHeaderAndEndpoint()
    {
        await VietnameseOnlyModuleAsync();

        var (res, json) = await ExportAsync();
        var list = await JsonOf(await _admin.GetAsync($"{Export}/warnings"));

        var sentence = JsonDocument.Parse(json).RootElement.GetProperty("warnings").EnumerateArray()
            .Select(w => w.GetString()!).Should().ContainSingle().Subject;
        sentence.Should().StartWith("以下名稱缺繁體中文，匯出的範本已用其他語系的文字補上：")
            .And.Contain("Ghi chú").And.Contain("Ghi chú / Mã");
        res.Headers.GetValues("X-Export-Warning-Count").Single().Should().Be("1");
        list.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().Equal(sentence);
        list.GetProperty("otherWarnings").GetArrayLength().Should().Be(0);
        var fills = list.GetProperty("nameFills").EnumerateArray().ToDictionary(
            g => g.GetProperty("kind").GetString()!, g => g.GetProperty("names").EnumerateArray().Select(n => n.GetString()!).ToList());
        fills["Module"].Should().Equal("Ghi chú");
        fills["Field"].Should().Contain("Ghi chú / Mã");
    }

    [Fact]
    public async Task CompleteTraditionalChinese_NoWarnings()
    {
        (await _admin.PostAsJsonAsync($"{Base}/modules", new { key = Key, name = new Dictionary<string, string> { ["zh-TW"] = "備註" } }))
            .EnsureSuccessStatusCode();

        var (res, json) = await ExportAsync();
        var list = await JsonOf(await _admin.GetAsync($"{Export}/warnings"));

        res.StatusCode.Should().Be(HttpStatusCode.OK, json);
        res.Headers.Contains("X-Export-Warning-Count").Should().BeFalse();
        JsonDocument.Parse(json).RootElement.TryGetProperty("warnings", out _).Should().BeFalse(json);
        list.GetProperty("warnings").GetArrayLength().Should().Be(0);
        list.GetProperty("nameFills").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task NameAtMaxLocalesWithoutZhTw_IsRejected_AndSoIsTheWarningList()
    {
        await VietnameseOnlyModuleAsync();
        var name = new I18nText(Enumerable.Range(0, DynamicModules.Application.Common.I18nNameRules.MaxLocales - 1)
            .Select(i => KeyValuePair.Create($"x{(char)('a' + i / 26)}{(char)('a' + i % 26)}", "n"))
            .Append(KeyValuePair.Create("vi", "Quá dài")));
        Db(db =>
        {
            var module = db.Set<Module>().Single(m => m.Key == Key);
            db.Entry(module).Property(nameof(Module.NameI18n)).CurrentValue = name;
        });

        var (res, body) = await ExportAsync();
        var list = await _admin.GetAsync($"{Export}/warnings");

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("Quá dài").And.Contain("30");
        list.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    private static readonly int LocaleCap = DynamicModules.Application.Common.I18nNameRules.MaxLocales;

    /// <summary><paramref name="count"/> 個沒安裝、也沒有繁中的語系，文字都是 <paramref name="text"/>。</summary>
    private static I18nText Uninstalled(int count, string text) => new(Enumerable.Range(0, count)
        .Select(i => KeyValuePair.Create($"x{(char)('a' + i / 26)}{(char)('a' + i % 26)}", text)));

    /// <summary>
    /// 模組名稱、一個欄位標籤、一條驗證規則的訊息改成只有沒安裝語系的文字；<paramref name="overflowing"/> 指定的那一個有 30 個語系，其餘 29 個。
    /// </summary>
    private async Task UninstalledOnlyTextsAsync(string? overflowing = null)
    {
        await VietnameseOnlyModuleAsync();
        var fieldId = 0L;
        Db(db => fieldId = db.Set<Field>().AsEnumerable().Single(f => f.LabelI18n.Values.GetValueOrDefault("vi") == "Mã").Id);
        var rules = await _admin.PutAsJsonAsync($"{Base}/modules/{Key}/rules", new
        {
            rules = new[]
            {
                new { kind = "validation", condition = new { all = Array.Empty<object>() }, targets = new[] { $"field:{fieldId}" },
                    message = Vi("Sai"), active = true }
            }
        });
        rules.StatusCode.Should().Be(HttpStatusCode.OK, await rules.Content.ReadAsStringAsync());
        I18nText Text(string which, string text) => Uninstalled(which == overflowing ? LocaleCap : LocaleCap - 1, text);
        Db(db =>
        {
            db.Set<Module>().Single(m => m.Key == Key).NameI18n = Text("module", "Auftrag");
            db.Set<Field>().Single(f => f.Id == fieldId).LabelI18n = Text("field", "Menge");
            db.Set<Rule>().Single().MessageI18n = Text("rule", "Falsch");
        });
    }

    /// <summary>資料庫裡的模組名稱、欄位標籤、規則訊息原文。</summary>
    private string StoredTexts()
    {
        var snapshot = "";
        Db(db => snapshot = JsonSerializer.Serialize(new
        {
            Modules = db.Set<Module>().OrderBy(m => m.Id).AsEnumerable().Select(m => m.NameI18n.Values).ToList(),
            Fields = db.Set<Field>().OrderBy(f => f.Id).AsEnumerable().Select(f => f.LabelI18n.Values).ToList(),
            Rules = db.Set<Rule>().OrderBy(r => r.Id).AsEnumerable().Select(r => r.MessageI18n?.Values).ToList()
        }));
        return snapshot;
    }

    [Fact]
    public async Task TwentyNineLocales_AreFilledToThirty_ImportBack_AndTheDatabaseIsUnchanged()
    {
        await UninstalledOnlyTextsAsync();
        var before = StoredTexts();

        var (res, json) = await ExportAsync();
        var list = await JsonOf(await _admin.GetAsync($"{Export}/warnings"));

        res.StatusCode.Should().Be(HttpStatusCode.OK, json);
        var module = JsonDocument.Parse(json).RootElement.GetProperty("modules")[0];
        var field = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").TryGetProperty("xaa", out var x) && x.GetString() == "Menge");
        foreach (var (text, filled) in new[]
        {
            (module.GetProperty("name"), "Auftrag"), (field.GetProperty("label"), "Menge"),
            (module.GetProperty("rules")[0].GetProperty("message"), "Falsch")
        })
        {
            text.EnumerateObject().Should().HaveCount(LocaleCap);
            text.GetProperty("zh-TW").GetString().Should().Be(filled);
        }
        var fills = list.GetProperty("nameFills").EnumerateArray().ToDictionary(
            g => g.GetProperty("kind").GetString()!, g => g.GetProperty("names").EnumerateArray().Select(n => n.GetString()!).ToList());
        fills["Module"].Should().Equal("Auftrag");
        fills["Field"].Should().Contain("Auftrag / Menge");
        fills["RuleMessage"].Should().Equal("Auftrag / Falsch");

        using var other = new TestApp();
        var imported = await other.AsUser("admin").PostAsync($"{Base}/templates/import",
            new StringContent(json, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync() + json);
        StoredTexts().Should().Be(before, "補值只改匯出的檔案");
    }

    [Theory]
    [InlineData("module", "Auftrag")]
    [InlineData("field", "Auftrag / Menge")]
    [InlineData("rule", "Auftrag / Falsch")]
    public async Task ThirtyLocalesWithoutZhTw_IsRejected_NamingTheItem_AndTheDatabaseIsUnchanged(string overflowing, string shown)
    {
        await UninstalledOnlyTextsAsync(overflowing);
        var before = StoredTexts();

        var (res, body) = await ExportAsync();

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateArray().Select(e => e.GetString())
            .Should().ContainSingle().Which.Should().Contain(shown).And.Contain(LocaleCap.ToString());
        StoredTexts().Should().Be(before);
    }

    [Fact]
    public async Task WarningList_HasTheSamePermissionAsExport()
    {
        await VietnameseOnlyModuleAsync();

        foreach (var client in new[] { _app.AsUser("planner01"), _app.AsUser(null) })
        {
            var export = await client.GetAsync(Export);
            var list = await client.GetAsync($"{Export}/warnings");
            export.IsSuccessStatusCode.Should().BeFalse();
            list.StatusCode.Should().Be(export.StatusCode);
        }
        (await _admin.GetAsync($"{Base}/modules/no-such/export-template/warnings")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
