using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 鏡像沖銷不檢查位數（s2g1 C-02）。API 層造不出「已存值超過目前位數」的分錄（位數來源被引用後就鎖住），所以直接呼叫元件。
/// 用本筆寫法的位數來源，解析不需要任何 repository。
/// </summary>
public class ScaleFromCheckTests
{
    private static readonly Field Places = new() { Id = 1, Key = "f_1", Type = FieldType.Integer, LabelI18n = new I18nText([KeyValuePair.Create("zh-TW", "位數")]) };

    private static readonly Field Qty = new()
    {
        Id = 2, Key = "f_2", Type = FieldType.Decimal, LabelI18n = new I18nText([KeyValuePair.Create("zh-TW", "數量")]),
        Config = new FieldConfig { Scale = 3, ScaleFrom = new ScaleFromConfig(1, false, null, false) }
    };

    private static async Task<Dictionary<string, string[]>> CheckAsync(IReadOnlySet<string>? mirrored)
    {
        var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var cache = new CachedSystemPolicy(scopes, TimeProvider.System, PolicyEnvironmentDefaults.Empty,
            new LocaleRegistry(scopes, TimeProvider.System, NullLogger<LocaleRegistry>.Instance), NullLogger<CachedSystemPolicy>.Instance);
        var locale = new RequestLocale(new ZhTw(), cache);
        var check = new ScaleFromCheck(new ScaleFromResolver(null!, null!), null!, null!, locale, BuiltinMessageCatalog.Instance);
        var module = new Module { Id = 1, Key = "m", Blocks = [new Block { Fields = [Places, Qty] }] };
        var values = new Dictionary<string, JsonElement?>
        {
            [Places.Key] = JsonSerializer.SerializeToElement(0), [Qty.Key] = JsonSerializer.SerializeToElement(1.5m)
        };
        var errors = new Dictionary<string, string[]>();
        await check.AddErrorsAsync(module, values, null, ErrorReader.Fixed(DynamicModules.Application.Dynamic.ReportService.TaskReportSource.Permissions), null, mirrored, errors, CancellationToken.None);
        return errors;
    }

    [Fact]
    public async Task Mirror_SkipsScaleCheck() => (await CheckAsync(new HashSet<string> { Qty.Key })).Should().BeEmpty();

    [Fact]
    public async Task NotMirrored_ExceedsScale_Error() =>
        (await CheckAsync(null))[Qty.Key].Should().Equal("小數最多 0 位（依「位數」的設定）");

    private sealed class ZhTw : ICurrentLocale
    {
        public string Locale => "zh-TW";
    }
}
