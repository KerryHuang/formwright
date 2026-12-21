using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>rf1 RF-09：parentFilter 進積木包（格式 12）：匯入驗證、開啟時翻譯代號、匯出往返。</summary>
[Trait("Category", "Postgres")]
public class ParentFilterPackageTests : IDisposable
{
    private const string OnContact = "\"parentFilter\": { \"sourceField\": \"order.customer\", \"targetField\": \"person.firm\" }";
    private const string OnReceiver = "\"parentFilter\": { \"sourceField\": \"order.customer\", \"targetField\": \"person.firm\", \"scope\": \"header\" }";

    private readonly ParentFilterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static string WithFilters(int formatVersion = 12) => ParentFilterRig.Package(formatVersion,
        new() { ["order.contact"] = OnContact, ["row.receiver"] = OnReceiver });

    private async Task Rejected(string package, string message)
    {
        var res = await _rig.Import(package);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        System.Text.RegularExpressions.Regex.Unescape(body).Should().Contain(message);
    }

    private static async Task AssertFilters(ParentFilterRig rig)
    {
        var contact = (await rig.Field("pick-order", "聯絡人")).GetProperty("config").GetProperty("parentFilter");
        contact.GetProperty("sourceFieldId").GetInt64().Should().Be(await rig.Id("pick-order", "客戶"));
        contact.GetProperty("targetFieldId").GetInt64().Should().Be(await rig.Id("pick-person", "所屬公司"));
        var receiver = (await rig.Field("pick-row", "收件人")).GetProperty("config").GetProperty("parentFilter");
        receiver.GetProperty("sourceFieldId").GetInt64().Should().Be(await rig.Id("pick-order", "客戶"));
        receiver.GetProperty("scope").GetString().Should().Be("header");

        var alpha = await rig.CreateFirm("往返甲");
        var beta = await rig.CreateFirm("往返乙");
        var other = await rig.CreatePerson("往返乙一", beta);
        (await rig.Post("pick-order", await rig.Order("錯", alpha, other))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task FormatBelow12_CannotCarryAParentFilter() => await Rejected(WithFilters(11), "config.parentFilter 要 formatVersion 12");

    [Fact]
    public async Task Open_TranslatesTheCodes_AndEnforcesTheFilter()
    {
        await _rig.Open(WithFilters());
        await AssertFilters(_rig);
    }

    [Theory]
    [InlineData("order.contact", """{ "sourceField": "order.subject", "targetField": "person.firm" }""", "上層欄位")]
    [InlineData("order.contact", """{ "sourceField": "person.firm", "targetField": "person.firm" }""", "上層欄位")]
    [InlineData("order.contact", """{ "sourceField": "order.contact", "targetField": "person.firm" }""", "上層欄位")]
    [InlineData("order.contact", """{ "sourceField": "order.customer", "targetField": "person.firm", "scope": "header" }""", "上層欄位")]
    [InlineData("row.receiver", """{ "sourceField": "order.customer", "targetField": "person.firm" }""", "上層欄位")]
    [InlineData("row.receiver", """{ "sourceField": "row.order", "targetField": "person.firm" }""", "上層欄位")]
    [InlineData("order.contact", """{ "sourceField": "order.customer", "targetField": "order.customer" }""", "比對欄位")]
    [InlineData("order.contact", """{ "sourceField": "order.customer", "targetField": "person.name" }""", "比對欄位")]
    [InlineData("order.contact", """{ "sourceField": "order.customer", "targetField": "person.goods" }""", "參照的對象不同")]
    [InlineData("order.contact", """{ "sourceField": "order.customer" }""", "比對欄位")]
    [InlineData("order.contact", """{ "sourceField": "order.customer", "targetField": "person.firm", "op": "eq" }""", "不認得")]
    [InlineData("order.contact", """{ "sourceField": "order.customer", "targetField": "person.firm", "scope": "row" }""", "scope")]
    public async Task BadSettings_AreRejectedAtImport(string field, string body, string message) =>
        await Rejected(ParentFilterRig.Package(12, new() { [field] = $"\"parentFilter\": {body}" }), message);

    [Fact]
    public async Task ParentFilterOnANonReference_AndCycles_AreRejected()
    {
        var text = ParentFilterRig.Package(12).Replace("\"label\": { \"zh-TW\": \"備註\" }, \"config\": {}",
            "\"label\": { \"zh-TW\": \"備註\" }, \"config\": { " + OnContact + " }");
        await Rejected(text, "上層過濾");

        var cycle = ParentFilterRig.Package(12, new() { ["order.contact"] = OnContact.Replace("order.customer", "order.second").Replace("person.firm", "person.mentor") })
            .Replace("""{ "code": "memo",""", """
                { "code": "second", "type": "reference", "label": { "zh-TW": "第二人" }, "config": { "refTarget": { "kind": "module", "key": "person" },
                  "parentFilter": { "sourceField": "order.contact", "targetField": "person.mentor" } } },
                { "code": "memo",
                """)
            .Replace("""{ "code": "goods", "type": "reference",""", """
                { "code": "mentor", "type": "reference", "label": { "zh-TW": "推薦人" }, "config": { "refTarget": { "kind": "module", "key": "person" } } },
                { "code": "goods", "type": "reference",
                """);
        await Rejected(cycle, "循環");
    }

    [Fact]
    public async Task Export_RoundTrips_IntoAnotherDatabase()
    {
        await _rig.Open(WithFilters());
        var exported = await _rig.Admin.GetAsync($"{ParentFilterRig.Apps}/{ParentFilterRig.AppId}/export");
        exported.StatusCode.Should().Be(HttpStatusCode.OK, await exported.Content.ReadAsStringAsync());
        var package = await JsonOf(exported);
        package.GetProperty("formatVersion").GetInt32().Should().Be(AppPackageData.CurrentFormatVersion);
        JsonElement Filter(string module, string label) => package.GetProperty("modules").EnumerateArray()
            .Single(m => m.GetProperty("code").GetString() == module)
            .GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("config").GetProperty("parentFilter");
        var contact = Filter("order", "聯絡人");
        contact.GetProperty("sourceField").GetString().Should().StartWith("order.");
        contact.GetProperty("targetField").GetString().Should().StartWith("person.");
        (contact.TryGetProperty("scope", out var scope) && scope.ValueKind != JsonValueKind.Null).Should().BeFalse();
        Filter("row", "收件人").GetProperty("scope").GetString().Should().Be("header");

        using var fresh = new ParentFilterRig();
        await fresh.Open(package.GetRawText());
        await AssertFilters(fresh);
    }

    [Fact]
    public async Task Export_FilterOnAnInactiveField_IsDropped_WithAWarning_AndTheFileReimports()
    {
        await _rig.Open(WithFilters());
        (await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{await _rig.Id("pick-person", "所屬公司")}/status", new { status = "inactive" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var exported = await _rig.Admin.GetAsync($"{ParentFilterRig.Apps}/{ParentFilterRig.AppId}/export");
        exported.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ExportWarningsAsync(_rig.Admin, ParentFilterRig.AppId)).Should().Contain(w => w.Contains("上層過濾"));
        var package = await JsonOf(exported);
        package.GetRawText().Should().NotContain("parentFilter");
        using var fresh = new ParentFilterRig();
        await fresh.Open(package.GetRawText());
    }

    /// <summary>R3：有給 parentFilter 就要是物件、型別正確，否則匯入就拒絕，不能開啟時默默丟掉限制。</summary>
    [Theory]
    [InlineData("true")]
    [InlineData("\"order.customer\"")]
    [InlineData("1")]
    [InlineData("[]")]
    [InlineData("""{ "sourceField": 1, "targetField": "person.firm" }""")]
    [InlineData("""{ "sourceField": "order.customer", "targetField": true }""")]
    [InlineData("""{ "sourceField": "order.customer", "targetField": "person.firm", "scope": 123 }""")]
    [InlineData("""{ "sourceField": "order.customer", "targetField": "person.firm", "scope": false }""")]
    public async Task WrongShapes_AreRejectedAtImport(string value) =>
        await Rejected(ParentFilterRig.Package(12, new() { ["order.contact"] = $"\"parentFilter\": {value}" }), "order.contact: config.parentFilter");

    [Fact]
    public async Task WrongShape_OnAContributedField_IsRejectedByTheSameRule()
    {
        var text = ParentFilterRig.Package(12).Replace("\"conversions\": [", """
            "contributions": [ { "master": "nope", "module": "thing", "block": { "code": "extra", "name": { "zh-TW": "延伸" } }, "fields": [
              { "code": "pick", "type": "reference", "label": { "zh-TW": "挑" }, "config": { "parentFilter": true } } ] } ],
            "conversions": [
            """);
        await Rejected(text, "config.parentFilter");
    }

    [Fact]
    public async Task NullParentFilter_MeansNotSet()
    {
        await _rig.Open(ParentFilterRig.Package(12, new()
        {
            ["order.contact"] = "\"parentFilter\": null",
            ["pickup.contact"] = "\"parentFilter\": { \"sourceField\": \"pickup.customer\", \"targetField\": \"person.firm\", \"scope\": null }"
        }));
        var config = (await _rig.Field("pick-order", "聯絡人")).GetProperty("config");
        (config.TryGetProperty("parentFilter", out var p) && p.ValueKind != JsonValueKind.Null).Should().BeFalse();
        (await _rig.Field("pick-pickup", "提貨人")).GetProperty("config").GetProperty("parentFilter").GetProperty("sourceFieldId").GetInt64()
            .Should().Be(await _rig.Id("pick-pickup", "提貨客戶"));
    }
}
