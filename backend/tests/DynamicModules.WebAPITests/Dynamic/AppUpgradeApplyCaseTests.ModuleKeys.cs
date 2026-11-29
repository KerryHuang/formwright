using System.Net;
using System.Net.Http.Json;
using FluentAssertions;

namespace DynamicModules.WebAPITests.Dynamic;

public partial class AppUpgradeApplyCaseTests
{
    /// <summary>#95 S6：moduleKeys 的代號照模組代碼格式驗，預覽與套用都擋，錯誤掛在那個模組上。</summary>
    [Theory]
    [InlineData("Bad Key")]
    [InlineData("1abc")]
    [InlineData("")]
    public async Task ModuleKeys_BadFormat_Is400_S6(string key)
    {
        await OpenAsync();
        await NewVersionAsync(p => p["modules"]!.AsArray().Add(Visit("sales")));
        var moduleKeys = new Dictionary<string, string> { ["visit"] = key };

        var preview = await _admin.PostAsJsonAsync($"{Apps}/{Key}/upgrade/preview", new { moduleKeys });
        preview.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await preview.Content.ReadAsStringAsync()).Should().Contain("moduleKeys.visit");
        var apply = await _admin.PostAsJsonAsync($"{Apps}/{Key}/upgrade", new { token = "x", items = new[] { "module:visit" }, moduleKeys });
        apply.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>#95 S6：兩個新模組取了同一個代號也算撞名，不能套用。</summary>
    [Fact]
    public async Task ModuleKeys_TwoNewModulesWithTheSameKey_Conflict_S6()
    {
        await OpenAsync();
        await NewVersionAsync(p =>
        {
            p["modules"]!.AsArray().Add(Visit("sales"));
            var other = Visit("sales");
            other["code"] = "callback";
            other["key"] = "crm-callback";
            other["name"] = Zh("回訪紀錄");
            p["modules"]!.AsArray().Add(other);
        });

        var preview = await PreviewAsync(new { moduleKeys = new Dictionary<string, string> { ["callback"] = "crm-visit" } });
        preview.GetProperty("keyConflicts").GetArrayLength().Should().Be(1);
        preview.GetProperty("canApply").GetBoolean().Should().BeFalse();
    }
}
