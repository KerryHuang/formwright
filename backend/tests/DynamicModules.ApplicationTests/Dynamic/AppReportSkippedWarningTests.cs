using System.Reflection;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>#164：報表略過警告的原因細節只有繁中，繁中介面要附上、其他語系省略。</summary>
public class AppReportSkippedWarningTests
{
    private sealed class Header(string locale) : ICurrentLocale { public string Locale => locale; }

    [Theory]
    [InlineData("zh-TW", "報表「各狀態筆數」引用了被排除的欄位，已略過（報表引用了積木包沒有的模組 ghost）")]
    [InlineData("en-US", "Report \"By status\" refers to an excluded field and was skipped")]
    public async Task ReportSkipped_ReasonOnlyInChinese(string locale, string expected)
    {
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var cache = new CachedSystemPolicy(scopes, TimeProvider.System, PolicyEnvironmentDefaults.Empty,
            new LocaleRegistry(scopes, TimeProvider.System, NullLogger<LocaleRegistry>.Instance), NullLogger<CachedSystemPolicy>.Instance);
        cache.Apply(PolicyCatalog.LocaleEnabled, "zh-TW,en-US", cache.NextSequence());
        var installer = new AppFlowInstaller(null!, null!, null!, null!, new RequestLocale(new Header(locale), cache),
            BuiltinMessageCatalog.Instance);   // 報表轉不出定義時，在用到其他相依前就略過
        var name = new I18nText([KeyValuePair.Create("zh-TW", "各狀態筆數"), KeyValuePair.Create("en-US", "By status")]);
        var report = new AppPackageReport("byStatus", name, [], new AppReportDefinition(1, "ghost", null, [], [], [], [], null, null, [], "table"));
        var package = JsonSerializer.Deserialize<AppPackageData>("{}")! with { Reports = [report] };
        var ids = new TemplateIdMap(new Dictionary<string, long>(), new Dictionary<string, string>(), new Dictionary<string, long>(),
            new Dictionary<string, long>(), new Dictionary<string, string>());
        var warnings = new List<string>();
        var method = typeof(AppFlowInstaller).GetMethod("InstallReportsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)method.Invoke(installer,
            [package, ids, new Dictionary<string, long>(), warnings, new List<AppReport>(), CancellationToken.None])!;

        warnings.Should().Equal(expected);
    }
}
