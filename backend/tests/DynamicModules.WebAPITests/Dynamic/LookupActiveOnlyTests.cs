using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>#277（格式 24）：查表只寫 activeField 時只做啟用過濾；指向本主檔與外部主檔都可以，匯出再匯入形狀不變。</summary>
public sealed class LookupActiveOnlyTests : PartnerEventTestKit
{
    private static string Master()
    {
        var node = L.Node(L.Master(24));
        L.FieldOf(node, "measure", "parentMeasure")["config"]!["lookup"] = JsonNode.Parse("""{ "activeField": "measure.active" }""");
        return node.ToJsonString();
    }

    private static string Doc()
    {
        var node = L.Node(L.DocApp(24));
        L.FieldOf(node, "log", "measure")["config"]!["lookup"] = JsonNode.Parse($$"""{ "activeField": "{{L.MasterId}}/measure.active" }""");
        return node.ToJsonString();
    }

    private static async Task<List<long>> PickableAsync(HttpClient admin, string module)
    {
        var field = (await FieldsByLabel(admin, module))[module == L.Log ? "measure" : "parentMeasure"];
        var light = await JsonOf(await admin.GetAsync($"{Base}/modules/{L.Measure}/records/light?size=100&sourceModule={module}&sourceField={field}"));
        return light.GetProperty("items").EnumerateArray().Select(i => long.Parse(i.GetProperty("key").GetString()!)).ToList();
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient admin, string module, Dictionary<string, object?> byLabel)
    {
        var f = await FieldsByLabel(admin, module);
        return await admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value) });
    }

    private static async Task<long> MeasureAsync(HttpClient admin, string code, bool? active)
    {
        var res = await PostAsync(admin, L.Measure, new() { ["code"] = code, ["name"] = code, ["places"] = 0, ["active"] = active });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Created, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("id").GetInt64();
    }

    private static async Task AssertFilteredAsync(HttpClient admin)
    {
        long on = await MeasureAsync(admin, "ON", true), blank = await MeasureAsync(admin, "BLANK", null),
            off = await MeasureAsync(admin, "OFF", false);

        foreach (var module in new[] { L.Log, L.Measure })
            (await PickableAsync(admin, module)).Should().Contain([on, blank], module).And.NotContain(off, module);
        foreach (var (id, status) in new[] { (on, HttpStatusCode.Created), (blank, HttpStatusCode.Created), (off, HttpStatusCode.BadRequest) })
        {
            var res = await PostAsync(admin, L.Log, new() { ["measure"] = id });
            res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());
        }
    }

    private async Task<JsonObject> ExportAsync(string app)
    {
        var res = await Admin.GetAsync($"{Apps}/{app}/export");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return L.Node(body);
    }

    [Fact]
    public async Task ActiveFieldOnly_FiltersPickerAndWrites_ExportReimportKeepsShape()
    {
        await L.ImportBothAsync(Admin, Master(), Doc());
        var stored = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{L.Log}"))).GetProperty("blocks")[0].GetProperty("fields")
            .EnumerateArray().Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "measure");
        stored.GetProperty("config").GetProperty("lookup").GetProperty("activeFieldId").GetInt64().Should().BePositive();
        // 表單拿到帶來源的挑選網址，下拉才會過濾
        var schema = await (await Admin.GetAsync($"{Base}/modules/{L.Log}/schema")).Content.ReadAsStringAsync();
        schema.Should().Contain($"sourceModule={L.Log}");
        await AssertFilteredAsync(Admin);

        var master = await ExportAsync(L.MasterId);
        var doc = await ExportAsync(L.DocId);

        ((int)master["formatVersion"]!).Should().Be(AppPackageData.CurrentFormatVersion);
        L.FieldOf(master, "measure", "parentMeasure")["config"]!["lookup"]!.ToJsonString().Should().Be("""{"activeField":"measure.active"}""");
        L.FieldOf(doc, "log", "measure")["config"]!["lookup"]!.ToJsonString().Should().Be($$"""{"activeField":"{{L.MasterId}}/measure.active"}""");

        using var empty = new TestApp();
        var admin = empty.AsUser();
        await L.ImportBothAsync(admin, master.ToJsonString(), doc.ToJsonString());
        await AssertFilteredAsync(admin);
    }

    private const string SecretName = "祕密單位名稱";

    private async Task<long> DisabledSecretAsync()
    {
        await L.ImportBothAsync(Admin, Master(), Doc());
        var res = await PostAsync(Admin, L.Measure, new() { ["code"] = "S", ["name"] = SecretName, ["places"] = 0, ["active"] = false });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Created, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("id").GetInt64();
    }

    private async Task HideFromSalesAsync(string field)
    {
        var key = await KeyAsync(L.Measure, field);
        Db(db =>
        {
            var id = db.Set<Field>().Single(f => f.Key == key).Id;
            var group = db.Set<PermissionGroup>().Single(g => g.Key == "sales");
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = id, Access = FieldAccess.Hidden });
            return db.SaveForTests();
        });
    }

    private void OwnScopeOnly(string module) => Db(db =>
    {
        var moduleId = db.Set<Module>().Single(m => m.Key == module).Id;
        foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
            db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = moduleId, GroupId = group.Id, Scope = DataScope.Own });
        return 0;
    });

    /// <summary>
    /// 非管理員直接送停用記錄的 Id：不論看不看得到啟用欄位、讀不讀得到目標，一律擋下；
    /// 只有讀得到那筆記錄的標題時，錯誤訊息才帶標題。
    /// </summary>
    [Theory]
    [InlineData("allVisible", true)]
    [InlineData("activeHidden", true)]
    [InlineData("titleHidden", false)]
    [InlineData("noRead", false)]
    [InlineData("outOfScope", false)]
    public async Task ActiveFieldOnly_NonAdminSubmitsInactiveId_Rejected_TitleOnlyWhenVisible(string access, bool showsTitle)
    {
        var off = await DisabledSecretAsync();
        Grant(L.Log);
        if (access != "noRead") Grant(L.Measure);
        if (access == "activeHidden") await HideFromSalesAsync("active");
        if (access == "titleHidden") await HideFromSalesAsync("name");
        if (access == "outOfScope") OwnScopeOnly(L.Measure);
        var field = (await FieldsByLabel(Admin, L.Log))["measure"];

        var res = await App.AsUser("sales01").PostAsJsonAsync($"{Base}/modules/{L.Log}/records",
            new { values = new Dictionary<string, object> { [field] = off } });

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain(field);
        if (showsTitle) body.Should().Contain(SecretName);
        else body.Should().NotContain(SecretName);
        Rows(L.Log).Should().BeEmpty();
    }

    [Fact]
    public async Task ActiveFieldOnly_Import_InactiveRecord_Rejected()
    {
        await DisabledSecretAsync();
        var csv = new ByteArrayContent(Encoding.UTF8.GetBytes($"measure\n{SecretName}\n"));

        var res = await Admin.PostAsync($"{Base}/modules/{L.Log}/import?commit=true",
            new MultipartFormDataContent { { csv, "file", "import.csv" } });

        var body = await res.Content.ReadAsStringAsync();
        body.Should().Contain("可選的範圍內");
        Rows(L.Log).Should().BeEmpty();
    }

    /// <summary>
    /// 事件回寫：來源單成立後單位才停用，過帳要建的記錄帶著停用 Id，整筆過帳擋下。事件以系統身分寫入，
    /// 但錯誤訊息說出什麼照按下過帳的人的權限判斷：看不到要建的那種單就只說整筆的通用訊息，看得到才說欄位，再看得到單位才帶標題。
    /// </summary>
    [Theory]
    [InlineData("admin", true)]
    [InlineData("allVisible", true)]
    [InlineData("titleHidden", false)]
    [InlineData("noRead", false)]
    [InlineData("outOfScope", false)]
    [InlineData("noTarget", false)]
    public async Task ActiveFieldOnly_EventWriteback_InactiveRecord_Rejected(string access, bool showsTitle)
    {
        await L.ImportBothAsync(Admin, Master(), Doc());
        var created = await PostAsync(Admin, L.Measure, new() { ["code"] = "S", ["name"] = SecretName, ["places"] = 0, ["active"] = true });
        var createdBody = await created.Content.ReadAsStringAsync();
        created.StatusCode.Should().Be(HttpStatusCode.Created, createdBody);
        var unit = JsonDocument.Parse(createdBody).RootElement.GetProperty("id").GetInt64();
        var thing = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = unit });
        var doc = await CreateAsync(L.Doc, new() { ["no"] = "D1" },
            new() { [L.Line] = [new() { ["thing"] = thing, ["measure"] = unit, ["qty"] = 1 }] });
        var off = await UpdateAsync(unit, new() { ["active"] = false }, L.Measure);
        off.StatusCode.Should().Be(HttpStatusCode.OK, await off.Content.ReadAsStringAsync());
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt);
        if (access != "noTarget") Grant(L.Log);
        if (access != "noRead") Grant(L.Measure);
        if (access == "titleHidden") await HideFromSalesAsync("name");
        if (access == "outOfScope") OwnScopeOnly(L.Measure);

        var res = await SetStatusAsync(L.Doc, doc, "posted", access == "admin" ? Admin : App.AsUser("sales01"));

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        if (access == "noTarget") body.Should().Contain("有欄位和本單目前的資料不符").And.NotContain("可選的範圍內");
        else body.Should().Contain("可選的範圍內");
        if (showsTitle) body.Should().Contain(SecretName);
        else body.Should().NotContain(SecretName);
        Rows(L.Log).Should().BeEmpty();
    }

    [Fact]
    public async Task ActiveFieldOnly_DefaultChain_DoesNotBringAnInactiveRecord()
    {
        var node = L.Node(Doc());
        L.FieldOf(node, "log", "measure")["config"]!["defaultChain"] =
            JsonNode.Parse($$"""[ { "ref": "thing", "field": "{{L.MasterId}}/thing.baseMeasure" } ]""");
        await L.ImportBothAsync(Admin, Master(), node.ToJsonString());
        var unit = await MeasureAsync(Admin, "U", true);
        var thing = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = unit });
        var measureKey = await KeyAsync(L.Log, "measure");

        async Task<JsonElement> LogAsync()
        {
            var res = await PostAsync(Admin, L.Log, new() { ["thing"] = thing });
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.Created, body);
            var id = JsonDocument.Parse(body).RootElement.GetProperty("id").GetInt64();
            return (await RecordAsync(id)).GetProperty("values");
        }

        (await LogAsync()).GetProperty(measureKey).GetInt64().Should().Be(unit);
        var off = await UpdateAsync(unit, new() { ["active"] = false }, L.Measure);
        off.StatusCode.Should().Be(HttpStatusCode.OK, await off.Content.ReadAsStringAsync());
        var after = await LogAsync();
        (after.TryGetProperty(measureKey, out var value) && value.ValueKind != JsonValueKind.Null).Should().BeFalse("停用的記錄不帶出，欄位留空");
    }
}
