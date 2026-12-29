using System.Net;
using DynamicModules.Application.Dynamic.DemoService.Commands.GenerateDemoData;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 從啟動設定觸發的 Demo 產生自己完整產生一次（約 900 步），和 <see cref="DemoGenerationCollection"/> 一樣獨佔執行。
/// 獨立成類別與 collection：CI 依類別切份，留在 DemoDataApiTests 裡會和它的 fixture 產生在同一份排隊序列跑（#163）。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DemoStartupGenerationCollection
{
    public const string Name = "DemoStartupGeneration";
}

[Collection(DemoStartupGenerationCollection.Name)]
public sealed class DemoSeedOnStartupApiTests
{
    [Fact]
    public async Task SeedOnStartup_True_GeneratesInBackground()
    {
        using var app = new DemoDataApiTests.DemoApp(fileDatabase: true) { SeedOnStartup = true };
        app.Settings["Demo:LoginEnabled"] = "true"; // Demo 站才有的種子（AI 服務連接器展示列，mcp4b AC-35）要走得到
        app.Gate.When = r => r is GenerateDemoDataRequest;
        var admin = app.AsUser();

        await app.Gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        (await app.CreateClient().GetAsync("/api/health")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(await admin.GetAsync(DemoDataApiTests.Status))).GetProperty("state").GetString().Should().Be("running");

        app.Gate.Release.SetResult();
        (await DemoDataApiTests.PollUntilDone(admin)).GetProperty("state").GetString().Should().Be("generated");

        // 真正的 Demo 站才寫公司識別（階段 5 設計 §11.5）：未登入就看得到虛構公司的 Logo、名稱與主色
        var theme = await JsonOf(await app.AsUser(null).GetAsync($"{Base}/theme"));
        theme.GetProperty("siteName").GetString().Should().Be("示範科技");
        theme.GetProperty("brand").GetProperty("primaryColor").GetString().Should().Be("#0E7C66");
        foreach (var variant in new[] { "light", "dark" })
            (await app.AsUser(null).GetAsync($"{Base}/brand/logo?variant={variant}")).StatusCode.Should().Be(HttpStatusCode.OK, variant);

        // AC-35：sales01 看得到兩個展示用連接器，一個有效、一個「被新的連線取代」
        var cards = (await JsonOf(await app.AsUser("sales01").GetAsync($"{Base}/me/mcp/tokens"))).EnumerateArray()
            .Select(t => (Name: t.GetProperty("name").GetString(), Kind: t.GetProperty("kind").GetString(), Host: t.GetProperty("redirectHost").GetString(),
                Status: t.GetProperty("status").GetString(), Reason: t.TryGetProperty("revokeReason", out var r) ? r.GetString() : null,
                Scopes: string.Join(',', t.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()))))
            .ToList();
        cards.Should().BeEquivalentTo([
            (Name: "Claude", Kind: "oauth", Host: "claude.ai", Status: "active", Reason: (string?)null, Scopes: "business.read"),
            (Name: "ChatGPT", Kind: "oauth", Host: "chatgpt.com", Status: "revoked", Reason: (string?)"replaced", Scopes: "business.read"),
        ]);
    }
}
