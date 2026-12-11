using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>套件格式 19（s2g1）：主檔套件可帶唯一類檢查（C-16）、主檔出廠記錄 seedRecords（C-17）。</summary>
[Trait("Category", "Postgres")]
public class AppFormat19Tests : PartnerEventTestKit
{
    private async Task<HttpResponseMessage> NewMeasureAsync(string code, string name, int places = 0)
    {
        var f = await FieldsByLabel(Admin, L.Measure);
        return await Admin.PostAsJsonAsync($"{Base}/modules/{L.Measure}/records",
            new { values = new Dictionary<string, object> { [f["code"]] = code, [f["name"]] = name, [f["places"]] = places } });
    }

    private static JsonObject MasterWith(Action<JsonObject> change, int formatVersion = 19)
    {
        var p = L.Node(L.Master(formatVersion));
        change(p);
        return p;
    }

    [Fact]
    public async Task Format18_MasterWithChecks_Rejected()
    {
        var body = await RejectedAsync(L.Master(18));
        body.Should().Contain("formatVersion 19 才支援 checks");
    }

    [Fact]
    public async Task Format19_MasterCountCheck_Installed_DuplicateCode400()
    {
        await L.ImportBothAsync(Admin);
        var first = await NewMeasureAsync("DUP", "第一");
        first.StatusCode.Should().Be(HttpStatusCode.Created, await first.Content.ReadAsStringAsync());
        var second = await NewMeasureAsync("DUP", "第二");
        var body = await second.Content.ReadAsStringAsync();
        second.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("代碼已經有了");
    }

    private async Task<JsonObject> ExportMasterAsync()
    {
        var res = await Admin.GetAsync($"{Apps}/{L.MasterId}/export");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return L.Node(body);
    }

    [Fact]
    public async Task Export_Master_KeepsUniquenessChecks()
    {
        await L.ImportBothAsync(Admin);
        var exported = await ExportMasterAsync();
        exported["checks"]!.AsArray().Select(c => (string)c!["code"]!).Should().Equal("lk-measure-code-unique");
    }

    [Fact]
    public async Task Export_Master_KeepsDeclaredSeedRecords_NotUserData()
    {
        await L.ImportBothAsync(Admin);
        (await NewMeasureAsync("C", "使用者自建")).EnsureSuccessStatusCode();
        var exported = await ExportMasterAsync();
        exported["seedRecords"].Should().NotBeNull();
        exported["seedRecords"]!.AsArray().Select(r => (string)r!["values"]!["code"]!).Should().Equal("A", "B");
    }

    /// <summary>匯出檔放進空系統：檢查照樣擋、出廠記錄照樣建立。</summary>
    [Fact]
    public async Task Export_Master_ReimportIntoEmptySystem_ChecksAndSeedsWork()
    {
        await L.ImportBothAsync(Admin);
        var exported = (await ExportMasterAsync()).ToJsonString();
        using var other = new TestApp();
        var admin = other.AsUser();
        await L.ImportBothAsync(admin, master: exported);
        var f = await FieldsByLabel(admin, L.Measure);
        var dup = await admin.PostAsJsonAsync($"{Base}/modules/{L.Measure}/records",
            new { values = new Dictionary<string, object> { [f["code"]] = "A", [f["name"]] = "重複", [f["places"]] = 0 } });
        var body = await dup.Content.ReadAsStringAsync();
        dup.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("代碼已經有了");
    }

    [Fact]
    public async Task Format19_MasterSumCheck_Rejected()
    {
        var body = await RejectedAsync(MasterWith(p =>
        {
            p["checks"]![0]!["function"] = "sum";
            p["checks"]![0]!["field"] = "measure.places";
        }).ToJsonString());
        body.Should().Contain("主檔積木包的檢查只收 count");
    }

    [Fact]
    public async Task Format19_MasterCheckOnForeignModule_Rejected()
    {
        var body = await RejectedAsync(MasterWith(p => p["checks"]![0]!["module"] = "nowhere").ToJsonString());
        body.Should().Contain("只能檢查本主檔的模組");
    }

    [Fact]
    public async Task Format19_MasterEvents_StillRejected()
    {
        var body = await RejectedAsync(MasterWith(p => p["events"] = JsonNode.Parse(
            """[ { "code": "x", "name": { "zh-TW": "x" }, "active": true, "source": "measure", "trigger": { "on": "create" }, "effects": [] } ]""")).ToJsonString());
        body.Should().Contain("主檔積木包不收 events");
    }

    private async Task<List<(long Id, string Name, int Places)>> MeasuresAsync()
    {
        var name = await KeyAsync(L.Measure, "name");
        var places = await KeyAsync(L.Measure, "places");
        return Rows(L.Measure).Select(r => (r.Id, r.Values.GetProperty(name).GetString()!, r.Values.GetProperty(places).GetInt32())).ToList();
    }

    [Fact]
    public async Task SeedRecords_FirstOpen_CreatesTwo()
    {
        await L.ImportBothAsync(Admin);
        (await MeasuresAsync()).Select(x => (x.Name, x.Places)).Should().Equal(("甲", 0), ("乙", 3));
    }

    [Fact]
    public async Task SeedRecords_EditedThenUpgrade_NotRecreatedNorOverwritten()
    {
        await L.ImportBothAsync(Admin);
        var seeded = await MeasuresAsync();
        var renamed = await UpdateAsync(seeded[0].Id, new() { ["name"] = "改過" }, L.Measure);
        renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync());
        var version = (await RecordAsync(seeded[1].Id)).GetProperty("rowVersion").GetString();
        var deleted = await Admin.DeleteAsync($"{Base}/records/{seeded[1].Id}?rowVersion={version}");
        deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync());

        var merged = await ImportAsync(L.Master(version: "1.0.1"));
        merged.StatusCode.Should().Be(HttpStatusCode.OK, await merged.Content.ReadAsStringAsync());
        var preview = await Admin.PostAsJsonAsync($"{Apps}/{L.MasterId}/upgrade/preview", new { });
        if (preview.IsSuccessStatusCode)
        {
            var token = (await JsonOf(preview)).GetProperty("token").GetString();
            var applied = await Admin.PostAsJsonAsync($"{Apps}/{L.MasterId}/upgrade", new { token, items = Array.Empty<object>() });
            applied.IsSuccessStatusCode.Should().BeTrue(await applied.Content.ReadAsStringAsync());
        }

        (await MeasuresAsync()).Select(x => x.Name).Should().Equal("改過");
    }

    [Fact]
    public async Task SeedRecords_AppClosedAndReopened_NotRecreated()
    {
        await L.ImportBothAsync(Admin);
        await CloseAsync(L.DocId);
        await ReopenAsync(L.DocId);
        (await MeasuresAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task SeedRecords_InNonMaster_Rejected()
    {
        var p = L.Node(L.DocApp());
        p["seedRecords"] = JsonNode.Parse("""[ { "module": "doc", "values": { "no": "x" } } ]""");
        await L.ImportOkAsync(Admin, L.Master());
        // s3c1 K-12：應用程式積木包從格式 30 起才能帶，29 以下整份拒絕（格式閘先擋）
        (await RejectedAsync(p.ToJsonString())).Should().Contain("formatVersion 30 才支援 應用程式積木包的 seedRecords");
    }

    [Fact]
    public async Task SeedRecords_Format18_Rejected()
    {
        var p = L.Node(L.Master(18));
        p.Remove("checks");
        (await RejectedAsync(p.ToJsonString())).Should().Contain("formatVersion 19 才支援 seedRecords");
    }

    [Theory]
    [InlineData("nowhere", "1")]
    [InlineData("places", "\"x\"")]
    public async Task SeedRecords_BadFieldCode_Rejected(string field, string value)
    {
        var p = L.Node(L.Master());
        p["seedRecords"]![0]!["values"]![field] = JsonNode.Parse(value);
        (await RejectedAsync(p.ToJsonString())).Should().Contain($"seedRecords[0].values.{field}");
    }

    [Fact]
    public async Task SeedRecords_ViolatesOwnCheck_OpenFails409()
    {
        var p = L.Node(L.Master());
        p["seedRecords"]![1]!["values"]!["code"] = "A";
        await ImportOkAsync(p.ToJsonString());
        await ImportOkAsync(L.DocApp());
        var res = await L.OpenAsync(Admin, L.DocId);   // 主檔不能直接開啟，隨使用它的應用程式開
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("代碼已經有了");
        Db(db => db.Set<App>().Any(a => a.Key == L.MasterId)).Should().BeFalse("整個開啟回滾");
    }
}
