using System.Net;
using FluentAssertions;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>整合卸除（s2e 設計 §4.15；驗收 T-B8）。</summary>
[Trait("Category", "Postgres")]
public class PartnerUninstallTests : PartnerEventTestKit
{
    /// <summary>格式 16 的 X（沒有 b2 的事件、沒有 toZ）：只有整合欄位與履約來源掛在 Y 身上。</summary>
    private static string XWithoutEvents() => P.XPackage(events: "", toZ: false, formatVersion: 16);

    [Fact]
    public async Task DeletePartner_IntegrationInstalled_BlockedByReference()   // T-B8(6)、V-B6：現況固定（卸除做之前是擋）
    {
        await SetupAsync(x: XWithoutEvents(), withZ: false, y: P.YPackage(formatVersion: 16));
        await CloseAsync(P.Y);
        var res = await DeleteAppAsync(P.Y);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("referenceField");
    }
}
