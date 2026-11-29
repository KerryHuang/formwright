using System.Net;
using System.Text;
using System.Text.Json;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesConversion;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>#154（pb2 設計 D-17）：匯入積木包回給呼叫端的格式錯誤一律用「積木包」。</summary>
public class BlockPackWordingTests
{
    [Fact]
    public async Task Import_IntegrationFieldUnknownModule_SaysBlockPack()
    {
        // PB2-23
        var json = P.OwnerPackage(fields: P.Fields.Replace("\"module\": \"t-doc\",", "\"module\": \"ghost\","));
        json.Should().Contain("\"module\": \"ghost\"");

        using var app = new TestApp();
        var res = await app.AsUser().PostAsync($"{Base}/apps/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var errors = JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateObject()
            .SelectMany(e => e.Value.EnumerateArray().Select(x => x.GetString()!)).ToList();
        errors.Should().Contain(e => e.Contains("擁有者模組 ghost 不在積木包內"));
        errors.Should().NotContain(e => e.Contains("套件"));
    }
}
