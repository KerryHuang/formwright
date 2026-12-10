using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #277：已開啟品項主檔 2.2.0（格式 23、排除模式加不成立條件）的系統照舊可裝可用，更新到現行內建版後
/// 換算明細的單位只剩啟用過濾。
/// </summary>
public sealed class ItemUomLookupUpgradeTests : IDisposable
{
    private const string Apps = Base + "/apps", Uom = "master-item-uom", Unit = "master-unit";
    private readonly string _oldDir = Path.Combine(Path.GetTempPath(), $"dm-oldapps-{Guid.NewGuid():N}");
    private readonly TestApp _old;
    private TestApp? _new;

    public ItemUomLookupUpgradeTests()
    {
        Directory.CreateDirectory(_oldDir);
        foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json"))
            File.Copy(file, Path.Combine(_oldDir, Path.GetFileName(file)));
        var path = Path.Combine(_oldDir, "item.app.json");
        var package = JsonNode.Parse(File.ReadAllText(path))!;
        package["formatVersion"] = 23;
        package["manifest"]!["version"] = "2.2.0";
        package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "item-uom")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "unit")!["config"]!["lookup"] = JsonNode.Parse("""
            { "module": "item-uom", "match": [ { "field": "item-uom.unit", "const": 0 } ], "candidates": "item-uom.unit",
              "except": true, "activeField": "unit.active" }
            """);
        File.WriteAllText(path, package.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        var catalog = AppCatalog.Load(_oldDir);
        _old = new TestApp { ExtraServices = s => { s.RemoveAll<AppCatalog>(); s.AddSingleton(catalog); } };
    }

    public void Dispose()
    {
        _new?.Dispose();
        _old.Dispose();
        Directory.Delete(_oldDir, true);
    }

    private static async Task<JsonElement> LookupAsync(HttpClient admin) =>
        (await JsonOf(await admin.GetAsync($"{Base}/modules/{Uom}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "單位")
            .GetProperty("config").GetProperty("lookup");

    private static async Task<int> PickableCountAsync(HttpClient admin)
    {
        var field = (await FieldsByLabel(admin, Uom))["單位"];
        var light = await JsonOf(await admin.GetAsync($"{Base}/modules/{Unit}/records/light?size=100&sourceModule={Uom}&sourceField={field}"));
        return light.GetProperty("items").GetArrayLength();
    }

    [Fact]
    public async Task Item220_LegacyLookup_Opens_ThenUpgradesToActiveFieldOnly()
    {
        var old = _old.AsUser();
        var opened = await old.PostAsJsonAsync($"{Apps}/packages/sales/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        (await LookupAsync(old)).GetProperty("except").GetBoolean().Should().BeTrue();
        (await PickableCountAsync(old)).Should().Be(12);

        _new = new TestApp(seedDemoPeople: false, sharedConnectionString: _old.ConnectionString);
        var admin = _new.AsUser();
        var previewed = await admin.PostAsJsonAsync($"{Apps}/sales/upgrade/preview", new { });
        previewed.StatusCode.Should().Be(HttpStatusCode.OK, await previewed.Content.ReadAsStringAsync());
        var preview = await JsonOf(previewed);
        var item = preview.GetProperty("masters").EnumerateArray().Single(m => m.GetProperty("id").GetString() == "item");
        var change = item.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "field:item-uom.unit");
        change.GetProperty("applicable").GetBoolean().Should().BeTrue();
        change.GetProperty("defaultSelected").GetBoolean().Should().BeTrue("客戶沒改過，預設帶入");

        var applied = await admin.PostAsJsonAsync($"{Apps}/sales/upgrade", new
        {
            token = preview.GetProperty("token").GetString(), items = Array.Empty<string>(),
            masters = new Dictionary<string, string[]> { ["item"] = ["field:item-uom.unit"] }
        });
        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());

        var lookup = await LookupAsync(admin);
        lookup.GetProperty("except").GetBoolean().Should().BeFalse();
        lookup.GetProperty("moduleId").GetInt64().Should().Be(0);
        lookup.GetProperty("match").GetArrayLength().Should().Be(0);
        lookup.GetProperty("activeFieldId").GetInt64().Should().BePositive();
        (await PickableCountAsync(admin)).Should().Be(12);

        // 升級後照樣過濾停用單位
        var light = await JsonOf(await admin.GetAsync($"{Base}/modules/{Unit}/records/light?size=100"));
        var first = long.Parse(light.GetProperty("items")[0].GetProperty("key").GetString()!);
        var record = await JsonOf(await admin.GetAsync($"{Base}/records/{first}"));
        var activeKey = (await FieldsByLabel(admin, Unit))["啟用"];
        var disabled = await admin.PutAsJsonAsync($"{Base}/records/{first}", new
        {
            values = new Dictionary<string, object> { [activeKey] = false }, rowVersion = record.GetProperty("rowVersion").GetString()
        });
        disabled.StatusCode.Should().Be(HttpStatusCode.OK, await disabled.Content.ReadAsStringAsync());
        (await PickableCountAsync(admin)).Should().Be(11);
    }
}
