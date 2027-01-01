using System.Net;
using DynamicModules.Application.Common.Visibility;
using FluentAssertions;
using S = DynamicModules.WebAPITests.Dynamic.AppTestPackagesS4p2;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>vg1 U4：結構循環的說明要帶一串節點的標題，一次問讀者關卡，不逐個節點問；節點重複（頭尾相同）不重複問。</summary>
[Trait("Category", "Postgres")]
public class StructureTitleCostTests() : PartnerEventTestKit(new ScopeHookApp())
{
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public async Task U4R3_Cycle_titles_are_read_in_one_go(int nodes)
    {
        await ImportOkAsync(S.Package(structures: true));
        await OpenAsync(S.Id);
        var parts = new List<long>();
        for (var i = 0; i < nodes; i++) parts.Add(await CreateAsync(S.Part, new() { ["name"] = $"料{i}" }));
        var plans = new List<long>();
        for (var i = 0; i < nodes; i++)
            plans.Add(await CreateAsync(S.Plan, new() { ["part"] = parts[i], ["label"] = "V1", ["from"] = "2026-01-01", ["baseQty"] = 1 },
                new() { [S.PlanPart] = [new() { ["part"] = parts[(i + 1) % nodes], ["qty"] = 1 }] }));
        foreach (var plan in plans.Take(nodes - 1)) (await SetStatusAsync(S.Plan, plan, "生效")).StatusCode.Should().Be(HttpStatusCode.OK);
        var calls = ((ScopeHookApp)App).GateCalls = [];

        var res = await SetStatusAsync(S.Plan, plans[^1], "生效");

        var body = SalesRig.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        for (var i = 0; i < nodes; i++) body.Should().Contain($"料{i}");
        calls.Count(c => c.Method == nameof(IRecordGate.LocateAsync) && c.Args[0] is long id && parts.Contains(id)).Should().Be(0, "不逐個節點找");
    }
}
