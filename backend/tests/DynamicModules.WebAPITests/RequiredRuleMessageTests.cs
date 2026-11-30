using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.LocaleTestKit;

namespace DynamicModules.WebAPITests;

/// <summary>必填規則自訂訊息（#181）：存檔被擋時用規則訊息、轉換補填照常列出、語系包可翻譯、套件只收驗證與必填的訊息。</summary>
public sealed class RequiredRuleMessageTests : IDisposable
{
    private const string Generic = "此欄位必填";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;
    private readonly HttpClient _sales;

    public RequiredRuleMessageTests()
    {
        _admin = _app.AsUser("admin");
        _sales = _app.AsUser("sales01");
    }

    public void Dispose() => _app.Dispose();

    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private static object Required(string target, object? condition = null, Dictionary<string, string>? message = null) =>
        new { kind = "required", condition = condition ?? new { all = Array.Empty<object>() }, targets = new[] { target }, message, active = true };

    private static object Gt(long field, int value) => new { field, op = "gt", value };

    private async Task PutRules(string key, params object[] rules) =>
        (await _admin.PutAsJsonAsync($"{Base}/modules/{key}/rules", new { rules })).EnsureSuccessStatusCode();

    /// <summary>模組：標題、數量（整數）、備註；已啟用並授權業務群組。</summary>
    private async Task<(string Key, string Title, (long Id, string Key, long BlockId) Qty, (long Id, string Key, long BlockId) Note)> Module(object? noteConfig = null)
    {
        var key = await CreateModule(_admin);
        var qty = await AddField(_admin, key, "integer");
        var note = await AddField(_admin, key, "text", noteConfig);
        await Activate(_admin, key);
        _app.GrantBusinessGroups(key);
        return (key, await TitleKey(_admin, key), qty, note);
    }

    private async Task<HttpResponseMessage> Post(string key, Dictionary<string, object> values, string? locale = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/modules/{key}/records") { Content = JsonContent.Create(new { values }) };
        if (locale is not null) req.Headers.Add("X-Locale", locale);
        return await _sales.SendAsync(req);
    }

    private static async Task<string?[]> ErrorsOf(HttpResponseMessage res, string errorKey)
    {
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("errors").GetProperty(errorKey).EnumerateArray().Select(e => e.GetString()).ToArray();
    }

    [Fact]
    public async Task Create_MessageFollowsLocale_WithFallback()
    {
        // RRM-05
        var m = await Module();
        await PutRules(m.Key, Required($"field:{m.Note.Id}", Gt(m.Qty.Id, 0),
            new() { ["zh-TW"] = "不合格時要寫處置說明", ["en-US"] = "Disposition is required when failed" }));
        Dictionary<string, object> Values() => new() { [m.Title] = "t", [m.Qty.Key] = 1 };

        (await ErrorsOf(await Post(m.Key, Values(), "zh-TW"), m.Note.Key)).Should().Equal("不合格時要寫處置說明");
        (await ErrorsOf(await Post(m.Key, Values(), "en-US"), m.Note.Key)).Should().Equal("Disposition is required when failed");
        (await ErrorsOf(await Post(m.Key, Values(), "th"), m.Note.Key)).Should().Equal("不合格時要寫處置說明");
    }

    [Fact]
    public async Task Create_FirstHoldingRuleWithMessageWins_FollowingRuleOrder()
    {
        // RRM-06
        var m = await Module();
        var target = $"field:{m.Note.Id}";
        var silent = Required(target, Gt(m.Qty.Id, 5));
        var three = Required(target, Gt(m.Qty.Id, 3), Zh("數量大於 3 要寫備註"));
        var one = Required(target, Gt(m.Qty.Id, 1), Zh("數量大於 1 要寫備註"));
        async Task<string?[]> Save(int qty) => await ErrorsOf(await Post(m.Key, new() { [m.Title] = "t", [m.Qty.Key] = qty }), m.Note.Key);

        await PutRules(m.Key, silent, three, one);
        (await Save(10)).Should().Equal("數量大於 3 要寫備註");
        (await Save(2)).Should().Equal("數量大於 1 要寫備註");

        await PutRules(m.Key, silent, one, three);
        (await Save(10)).Should().Equal("數量大於 1 要寫備註");
    }

    [Fact]
    public async Task Create_ConfigRequiredField_ShowsRuleMessageOnlyWhenRuleHolds()
    {
        // RRM-07
        var m = await Module(new { required = true });
        await PutRules(m.Key, Required($"field:{m.Note.Id}", Gt(m.Qty.Id, 5), Zh("大量訂購要寫備註")));
        async Task<string?[]> Save(int qty) => await ErrorsOf(await Post(m.Key, new() { [m.Title] = "t", [m.Qty.Key] = qty }), m.Note.Key);

        (await Save(1)).Should().Equal(Generic);
        (await Save(10)).Should().Equal("大量訂購要寫備註");
    }

    [Fact]
    public async Task Create_HiddenTarget_NotRequired()
    {
        // RRM-08
        var m = await Module();
        await PutRules(m.Key,
            Required($"field:{m.Note.Id}", Gt(m.Qty.Id, 0), Zh("要寫備註")),
            new { kind = "visibility", condition = Gt(m.Qty.Id, 100), targets = new[] { $"field:{m.Note.Id}" }, active = true });

        var res = await Post(m.Key, new() { [m.Title] = "t", [m.Qty.Key] = 1 });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("hidden")]
    [InlineData("readOnly")]
    public async Task Create_UnwritableByPermission_NotCheckedAndMessageNotExposed(string access)
    {
        // D-13：無權寫入的欄位不檢查必填，規則訊息不會露出
        var m = await Module();
        await PutRules(m.Key, Required($"field:{m.Note.Id}", message: Zh("機密：要寫備註")));
        (await ErrorsOf(await Post(m.Key, new() { [m.Title] = "t" }), m.Note.Key)).Should().Equal("機密：要寫備註");
        var salesId = (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("key").GetString() == "sales").GetProperty("id").GetInt64();
        var privileges = new { read = true, add = true, edit = true, delete = true, printExport = true, pricing = true, approve = false };
        (await _admin.PutAsJsonAsync($"{Base}/modules/{m.Key}/permissions", new
        {
            groups = new[] { new { groupId = salesId, privileges, scope = "all" } },
            users = Array.Empty<object>(),
            fields = new[] { new { fieldId = m.Note.Id, groupId = salesId, access } },
            options = Array.Empty<object>()
        })).EnsureSuccessStatusCode();

        var res = await Post(m.Key, new() { [m.Title] = "t" });

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Created, body);
        body.Should().NotContain("機密");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("th")]
    public async Task Create_MessageFallsBackToSystemDefaultLocale_BeforeZhTw(string? locale)
    {
        // 系統預設語系是英文：沒指定語系、或規則訊息沒有要求的語系時，先退到英文再退繁中
        var m = await Module();
        await PutRules(m.Key, Required($"field:{m.Note.Id}", message: new() { ["zh-TW"] = "要寫備註", ["en-US"] = "Note required" }));
        var set = await _admin.PutAsJsonAsync($"{Base}/system/policies/locale.default", new { value = "en-US" });
        set.StatusCode.Should().Be(HttpStatusCode.OK, await set.Content.ReadAsStringAsync());

        (await ErrorsOf(await Post(m.Key, new() { [m.Title] = "t" }, locale), m.Note.Key)).Should().Equal("Note required");
    }

    [Fact]
    public async Task ConversionInputs_ListsRequiredFieldWithCustomMessage()
    {
        // RRM-09
        var src = await CreateModule(_admin);
        var dst = await CreateModule(_admin);
        var from = await AddField(_admin, dst, "reference", new { refTarget = new { kind = "module", key = src }, readOnly = true });
        var receiver = await AddField(_admin, dst, "text");
        await PutRules(dst, Required($"field:{receiver.Id}", message: Zh("請填收件人")));
        await Activate(_admin, src);
        await Activate(_admin, dst);
        var (srcTitle, dstTitle) = (await TitleKey(_admin, src), await TitleKey(_admin, dst));
        var conversion = "cv-" + Guid.NewGuid().ToString("N")[..8];
        var defined = await _admin.PostAsJsonAsync($"{Base}/conversions", new
        {
            key = conversion, name = Zh("轉換"), sourceModuleKey = src, targetModuleKey = dst, active = true,
            definition = new
            {
                sourceStates = Array.Empty<long>(),
                header = new { sourceFieldId = from.Id, copy = new[] { new { from = long.Parse(srcTitle[2..]), to = long.Parse(dstTitle[2..]) } } },
                lines = (object?)null
            }
        });
        defined.StatusCode.Should().Be(HttpStatusCode.Created, await defined.Content.ReadAsStringAsync());
        var record = await JsonOf(await _admin.PostAsJsonAsync($"{Base}/modules/{src}/records", new { values = new Dictionary<string, object> { [srcTitle] = "S" } }));

        var res = await _admin.GetAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}/conversions/{conversion}/inputs");

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).EnumerateArray().Select(e => e.GetString()).Should().Equal(receiver.Key);
    }

    [Fact]
    public async Task LocaleTemplate_ContainsRequiredRuleMessage()
    {
        // RRM-13
        var m = await Module();
        await PutRules(m.Key, Required($"field:{m.Note.Id}", message: Zh("不合格時要寫處置說明")));
        var moduleId = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{m.Key}"))).GetProperty("id").GetInt64();

        var res = await _admin.GetAsync($"{I18n}/locales/en-US/template?scopes=designData&designModule={moduleId}");

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var item = (await JsonOf(res)).GetProperty("designData").EnumerateObject()
            .Should().ContainSingle(p => p.Name.StartsWith("local:rule:", StringComparison.Ordinal)).Subject;
        item.Value.GetProperty("source").GetString().Should().Be("不合格時要寫處置說明");
    }

    // ── 套件與範本（D-10、RRM-11）──

    [Theory]
    [InlineData("visibility", """{"zh-TW":"x"}""", "只有驗證與必填規則能帶訊息")]
    [InlineData("readOnly", """{"zh-TW":"x"}""", "只有驗證與必填規則能帶訊息")]
    [InlineData("required", """{"zh-TW":"x"}""", null)]
    [InlineData("required", """{"zh-TW":" ","en-US":""}""", null)]
    [InlineData("required", """{"en-US":"x"}""", "的訊息必須有繁體中文")]
    [InlineData("required", """{"zh-TW":" ","en-US":"x"}""", "的訊息必須有繁體中文")]
    [InlineData("validation", """{"zh-TW":"x"}""", null)]
    [InlineData("validation", """{"en-US":"x"}""", "的訊息必須有繁體中文")]
    [InlineData("validation", "null", "的訊息必須有繁體中文")]
    public async Task ImportTemplate_ChecksRuleMessage(string kind, string message, string? error)
    {
        (await _admin.PostAsJsonAsync($"{Base}/templates/order/instantiate", new { })).EnsureSuccessStatusCode();
        var pkg = System.Text.Json.Nodes.JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/order/export-template")).Content.ReadAsStringAsync())!.AsObject();
        pkg["key"] = "order-copy";
        var module = pkg["modules"]!.AsArray()[0]!;
        var field = (string)module["blocks"]![0]!["fields"]![0]!["code"]!;
        module["rules"] = System.Text.Json.Nodes.JsonNode.Parse(
            $$$"""[{"kind":"{{{kind}}}","condition":{"all":[]},"targets":["field:{{{field}}}"],"message":{{{message}}}}]""");

        var res = await _admin.PostAsync($"{Base}/templates/import", new StringContent(pkg.ToJsonString(), Encoding.UTF8, "application/json"));

        var body = await res.Content.ReadAsStringAsync();
        if (error is null) { res.StatusCode.Should().Be(HttpStatusCode.Created, body); return; }
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        JsonDocument.Parse(body).RootElement.GetProperty("errors").GetProperty("template").EnumerateArray().Select(e => e.GetString())
            .Should().ContainSingle().Which.Should().Contain("規則 1").And.EndWith(error);
    }
}
