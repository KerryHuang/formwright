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
        app.Gate.When = r => r is GenerateDemoDataRequest;
        var admin = app.AsUser();

        await app.Gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        (await app.CreateClient().GetAsync("/api/health")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(await admin.GetAsync(DemoDataApiTests.Status))).GetProperty("state").GetString().Should().Be("running");

        app.Gate.Release.SetResult();
        (await DemoDataApiTests.PollUntilDone(admin)).GetProperty("state").GetString().Should().Be("generated");
    }
}
