using System.Net;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2g4 審查 R4：同一本餘額被兩本佔用帳佔用時，可用量合計扣除兩本的佔用，不會超佔。</summary>
public sealed partial class AllocationCoreTests
{
    [Fact]
    public async Task R4_TwoAllocationLedgersOnSameBalance_SumBoth_NoOverClaim()
    {
        var thing = await SetupAsync();
        var first = await CreateAsync(Doc, ("物件", thing), ("數量", 8));
        (await _admin.PostAsync($"{Base}/records/{first}/actions/tal-hold-now", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await AvailableAsync(thing)).Should().Be(2m);
        (await JsonOf(await _admin.GetAsync($"{Base}/allocations/{Hold2}/available?dims={thing}"))).GetProperty("available").GetDecimal()
            .Should().Be(2m, "第二本帳看到的可用量也扣掉第一本的佔用");

        var second = await CreateAsync(Doc, ("物件", thing), ("數量", 8));
        var res = await _admin.PostAsync($"{Base}/records/{second}/actions/tal-hold2-now", null);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(res));
        (await Body(res)).Should().Contain("AllocationShort");

        var small = await CreateAsync(Doc, ("物件", thing), ("數量", 2));
        (await _admin.PostAsync($"{Base}/records/{small}/actions/tal-hold2-now", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await AvailableAsync(thing)).Should().Be(0m);
        var row = (await JsonOf(await _admin.GetAsync($"{Base}/allocations/{Hold}/availability"))).GetProperty("rows").EnumerateArray().Single();
        row.GetProperty("allocated").GetDecimal().Should().Be(10m, "報表的已佔用是兩本帳合計");
        row.GetProperty("available").GetDecimal().Should().Be(0m);

        // 減少現量：扣量守衛以合計佔用判斷，只提醒一次
        var shrink = await PostAsync(Stock, null, ("物件", thing), ("數量", -1), ("說明", "盤虧"));
        var text = await Body(shrink);
        shrink.StatusCode.Should().Be(HttpStatusCode.Conflict, text);
        text.Should().Contain("AllocationGuardWarning");
        System.Text.RegularExpressions.Regex.Matches(text, "測試物件").Count.Should().Be(1, text);
    }
}
