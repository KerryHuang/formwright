using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.WebAPITests.Dynamic;

public partial class AppUpgradeApplyCaseTests
{
    private void RemoveBaseline() => Change((db, _) =>
        db.Set<AppBaseline>().Remove(db.Set<AppBaseline>().Single(x => x.AppId == db.Set<App>().Single(a => a.Key == Key).Id)));

    private static Dictionary<string, (string? Mode, long? GroupId)> Choices(JsonElement preview) =>
        preview.GetProperty("groups").EnumerateArray().ToDictionary(g => g.GetProperty("code").GetString()!, g =>
        {
            var c = g.GetProperty("choice");
            return (c.GetProperty("mode").GetString(),
                c.TryGetProperty("groupId", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt64() : (long?)null);
        });

    /// <summary>#95 S13：沒有基準時，Key 等於代號的群組建議「對應」，其餘建議「略過」，不建議「建立新群組」。</summary>
    [Fact]
    public async Task NoBaseline_SuggestsMapForSameKey_OtherwiseSkip_S13()
    {
        await OpenAsync();
        long existing = 0;
        Change((db, _) =>
        {
            var group = db.Set<PermissionGroup>().Single(g => g.Key == "sales-manager");
            group.Key = "support";
            existing = group.Id;
        });
        await NewVersionAsync(p => p["groups"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""{ "code": "support", "name": { "zh-TW": "客服專員" } }""")));
        RemoveBaseline();

        var choices = Choices(await PreviewAsync());
        choices["support"].Should().Be(("map", existing));
        choices["sales"].Mode.Should().Be("map", "種子本來就有同 Key 的群組");
        choices["salesLead"].Should().Be(("skip", (long?)null));
    }

    /// <summary>對照：有基準時，新版新增、對不到 Key 的群組仍建議「建立新群組」。</summary>
    [Fact]
    public async Task WithBaseline_NewGroupStillSuggestsCreate_S13()
    {
        await OpenAsync();
        await NewVersionAsync(p => p["groups"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""{ "code": "support", "name": { "zh-TW": "客服專員" } }""")));
        Choices(await PreviewAsync())["support"].Should().Be(("create", (long?)null));
    }
}
