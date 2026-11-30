using System.Reflection;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using FluentAssertions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>#98：升級的嚴格模式缺引用時，訊息指向缺的那一項。</summary>
public class AppFlowInstallerStrictTests
{
    private static async Task<string> StrictFailureAsync(Dictionary<string, long> fields, Dictionary<string, long> options)
    {
        var installer = new AppFlowInstaller(null!, null!, null!, null!, null!, null!);   // 嚴格模式缺引用時在用到任何相依前就回失敗
        var workflow = new AppWorkflow("deal", "status", "draft",
            [new AppWorkflowState("draft", false, null, null), new AppWorkflowState("sent", false, null, null)], []);
        var package = (AppPackageData)System.Text.Json.JsonSerializer.Deserialize<AppPackageData>("{}")! with { Workflows = [workflow] };
        var ids = new TemplateIdMap(fields, new Dictionary<string, string>(), options, new Dictionary<string, long>(),
            new Dictionary<string, string> { ["deal"] = "deal" });
        var method = typeof(AppFlowInstaller).GetMethod("SaveWorkflowsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(installer,
            [package, ids, new Dictionary<string, long>(), new List<string>(), true, CancellationToken.None])!;
        await task;
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var failure = (ServiceResult)result.GetType().GetField("Item1")!.GetValue(result)!;
        return failure.Errors.Values.Single().Single();
    }

    [Fact]
    public async Task MissingStatusOption_NamesTheOption() =>
        (await StrictFailureAsync(new() { ["deal.status"] = 1 }, new() { ["deal.draft"] = 2 }))
            .Should().Be(AppMessages.UpgradeStrictMissing("deal.sent"));

    [Fact]
    public async Task MissingStatusField_NamesTheField() =>
        (await StrictFailureAsync([], new() { ["deal.draft"] = 2, ["deal.sent"] = 3 }))
            .Should().Be(AppMessages.UpgradeStrictMissing("status"));
}
