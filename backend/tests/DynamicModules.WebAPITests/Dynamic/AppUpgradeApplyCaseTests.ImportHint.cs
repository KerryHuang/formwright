using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

public partial class AppUpgradeApplyCaseTests
{
    private const string ImportHint = "已匯入新版，已開啟的積木包可以到更新頁套用";

    private async Task<List<string?>> ImportNewerWarningsAsync(string version)
    {
        var p = V1();
        p["manifest"]!["version"] = version;
        var res = await Import(p);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).ToList();
    }

    /// <summary>#95 S11：匯入較新版本時，只有已開啟（使用中）的積木包才提示到更新頁套用；沒開啟、已關閉的沒有。</summary>
    [Fact]
    public async Task ImportNewerVersion_HintsOnlyWhenOpened_S11()
    {
        (await Import(V1())).StatusCode.Should().Be(HttpStatusCode.Created);
        (await ImportNewerWarningsAsync("1.0.1")).Should().NotContain(ImportHint, "還沒開啟");

        var open = await _admin.PostAsJsonAsync($"{Apps}/packages/{Key}/open",
            new { groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "create" }, ["salesLead"] = new { mode = "create" } } });
        open.StatusCode.Should().Be(HttpStatusCode.Created, await open.Content.ReadAsStringAsync());
        (await ImportNewerWarningsAsync("1.0.2")).Should().Contain(ImportHint);

        var close = await _admin.PostAsJsonAsync($"{Apps}/{Key}/close", new { cascade = false });
        close.StatusCode.Should().Be(HttpStatusCode.OK, await close.Content.ReadAsStringAsync());
        (await ImportNewerWarningsAsync("1.0.3")).Should().NotContain(ImportHint, "已關閉");
    }
}
