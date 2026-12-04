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
}
