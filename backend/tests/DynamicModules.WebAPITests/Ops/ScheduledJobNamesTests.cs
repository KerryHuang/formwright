using System.Text.Json;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.WebAPITests.Ops;

/// <summary>
/// 監控總覽的排程器列表依 <c>ops.jobs.names.{工作代碼}</c> 顯示名稱，沒有鍵就露出原始代碼（o3b 本機走查發現 <c>ops.telemetry</c> 漏了）。
/// 每個註冊的排程工作在四個內建語系都要有名稱。
/// </summary>
public class ScheduledJobNamesTests
{
    [Fact]
    public void EveryRegisteredJob_HasNameInAllBuiltinLocales()
    {
        using var app = new TestApp();
        var keys = app.Services.GetServices<IScheduledJob>().Select(j => j.Key).ToList();
        keys.Should().Contain("ops.telemetry");

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "shared", "i18n"))) dir = dir.Parent;
        dir.Should().NotBeNull("找不到 shared/i18n");
        foreach (var locale in new[] { "zh-TW", "en-US", "th", "vi" })
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "shared", "i18n", locale, "ui.json")));
            var names = doc.RootElement.GetProperty("ops").GetProperty("jobs").GetProperty("names");
            foreach (var key in keys)
            {
                var node = key.Split('.').Aggregate((JsonElement?)names,
                    (n, part) => n is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(part, out var c) ? c : null);
                node?.ValueKind.Should().Be(JsonValueKind.String, $"{locale} 缺 ops.jobs.names.{key}");
                node.Should().NotBeNull($"{locale} 缺 ops.jobs.names.{key}");
            }
        }
    }
}
