using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 更新頁的權限類項目與分錄項目沒有自己的名稱（票 #158）：後端用客戶現在的模組、欄位、選項、群組名稱組出多語標題，
/// 現況沒有的（這次才會建的群組）用新版套件的名稱，畫面不出現代號與群組 id。
/// </summary>
public class AppUpgradeLabelTests : IDisposable
{
    private const string Id = "ul";
    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private const string Package = """
        {
          "format": "formwright-app", "formatVersion": 8,
          "manifest": { "id": "ul", "version": "1.0.0", "name": { "zh-TW": "標題測試" } },
          "groups": [ { "code": "sales", "name": { "zh-TW": "業務" } } ],
          "modules": [
            { "code": "ord", "key": "ul-ord", "name": { "zh-TW": "套件訂單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "表頭" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "單號" }, "config": {} },
                { "code": "amount", "type": "decimal", "label": { "zh-TW": "套件金額" }, "config": { "scale": 0 } },
                { "code": "kind", "type": "enum", "label": { "zh-TW": "類別" }, "config": {}, "options": [ { "code": "vip", "label": { "zh-TW": "套件大戶" } } ] },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" }, "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "ord" } } }
              ] } ],
              "permissions": [ { "group": "sales", "scope": "all",
                "privileges": { "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false } } ] }
          ],
          "fieldAccess": [ { "field": "ord.amount", "group": "sales", "access": "readOnly" } ],
          "optionScopes": [ { "option": "ord.vip", "groups": ["sales"] } ]
        }
        """;

    /// <summary>匯入新版（同 id 再匯入回 200，第一次是 201，用 <see cref="SharedMasterRig.ImportAsync"/>）。</summary>
    private async Task ImportNewVersionAsync(JsonNode package)
    {
        var res = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import",
            new StringContent(package.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> PreviewAsync(string key)
    {
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{key}/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        return await JsonOf(res);
    }

    private static string? Label(JsonElement preview, string id, string locale = "zh-TW")
    {
        var item = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);
        return item.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.Object && l.TryGetProperty(locale, out var t) ? t.GetString() : null;
    }

    private static I18nText Zh(string text) => new([KeyValuePair.Create("zh-TW", text)]);

    /// <summary>開啟 1.0.0、客戶把名稱改掉，再匯入四類都有變動的 1.1.0（權限多一個這次才會建的群組、新設分錄）。</summary>
    private async Task<(long Sales, JsonElement Preview)> RenamedAndUpgradedAsync()
    {
        await _rig.ImportAsync(Package);
        var sales = _rig.GroupId("sales-manager");
        await _rig.OpenOkAsync(Id, new { groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "map", groupId = sales } } });
        var amount = _rig.FieldId(Id, "ord.amount");
        var kind = _rig.FieldId(Id, "ord.kind");
        _rig.Db(db =>
        {
            db.Set<Module>().Single(m => m.Key == "ul-ord").NameI18n = Zh("客戶訂單");
            db.Set<Field>().Single(f => f.Id == amount).LabelI18n = Zh("客戶金額");
            db.Set<FieldOption>().Single(o => o.FieldId == kind).LabelI18n = Zh("客戶大戶");
            db.Set<PermissionGroup>().Single(g => g.Id == sales).NameI18n =
                new I18nText([KeyValuePair.Create("zh-TW", "客戶業務"), KeyValuePair.Create("en-US", "Sales team")]);
        });

        var next = JsonNode.Parse(Package)!;
        next["manifest"]!["version"] = "1.1.0";
        next["groups"]!.AsArray().Add(JsonNode.Parse("""{ "code": "audit", "name": { "zh-TW": "稽核", "en-US": "Auditor" } }"""));
        var permissions = next["modules"]![0]!["permissions"]!.AsArray();
        permissions[0]!["privileges"]!["delete"] = true;
        permissions.Add(JsonNode.Parse("""
            { "group": "audit", "scope": "all", "privileges": { "read": true, "add": false, "edit": false, "delete": false, "printExport": false, "pricing": false, "approve": false } }
            """));
        next["fieldAccess"]![0]!["access"] = "hidden";
        next["optionScopes"]![0]!["groups"] = new JsonArray("sales", "audit");
        next["ledgers"] = JsonNode.Parse("""[ { "module": "ord", "reversalField": "ord.reverses", "negate": ["ord.amount"], "swap": [] } ]""");
        await ImportNewVersionAsync(next);
        return (sales, await PreviewAsync(Id));
    }

    [Fact]
    public async Task Permission_IsModuleAndGroup_UsingCurrentNames()
    {
        var (sales, preview) = await RenamedAndUpgradedAsync();
        Label(preview, $"permission:ord:{sales}").Should().Be("客戶訂單：客戶業務");
    }

    [Fact]
    public async Task FieldAccess_IsModuleFieldAndGroup()
    {
        var (sales, preview) = await RenamedAndUpgradedAsync();
        Label(preview, $"fieldAccess:ord.amount:{sales}").Should().Be("客戶訂單.客戶金額：客戶業務");
    }

    [Fact]
    public async Task OptionScope_IsModuleAndOption()
    {
        var (_, preview) = await RenamedAndUpgradedAsync();
        Label(preview, "optionScope:ord.vip").Should().Be("客戶訂單：客戶大戶");
    }

    [Fact]
    public async Task Ledger_IsModuleName()
    {
        var (_, preview) = await RenamedAndUpgradedAsync();
        Label(preview, "ledger:ord").Should().Be("客戶訂單");
    }

    /// <summary>這次才會建的群組用新版套件的名稱；某個名稱缺這個語系時沿退回鏈用別的語系，不退回代號。</summary>
    [Fact]
    public async Task NewGroup_UsesPackageName_AndMissingLocaleFallsBack()
    {
        var (sales, preview) = await RenamedAndUpgradedAsync();
        Label(preview, "permission:ord:-1").Should().Be("客戶訂單：稽核");
        Label(preview, "permission:ord:-1", "en-US").Should().Be("客戶訂單: Auditor", "模組只有繁中名稱");
        Label(preview, $"permission:ord:{sales}", "en-US").Should().Be("客戶訂單: Sales team");
    }

    private static I18nText Texts(params (string Locale, string Text)[] texts) => new(texts.Select(t => KeyValuePair.Create(t.Locale, t.Text)));

    /// <summary>標題的每個語系照自己的退回鏈組（含自訂上層語系），不是照這次請求（繁中）的退回鏈：日文缺的段落先退英文。</summary>
    [Fact]
    public async Task EachLocale_FallsBackAlongItsOwnChain()
    {
        await LocaleTestKit.InstallAsync(_rig.App, "ja", "日本語", "en-US");
        var (sales, _) = await RenamedAndUpgradedAsync();
        _rig.Db(db =>
        {
            db.Set<Module>().Single(m => m.Key == "ul-ord").NameI18n = Texts(("zh-TW", "客戶訂單"), ("en-US", "Orders"));
            db.Set<PermissionGroup>().Single(g => g.Id == sales).NameI18n = Texts(("zh-TW", "客戶業務"), ("ja", "営業"));
        });

        var preview = await PreviewAsync(Id);

        Label(preview, $"permission:ord:{sales}", "ja").Should().Be("Orders: 営業");
        Label(preview, $"permission:ord:{sales}", "en-US").Should().Be("Orders: 客戶業務", "英文缺群組名稱，退系統預設語系");
        Label(preview, $"permission:ord:{sales}").Should().Be("客戶訂單：客戶業務");
    }

    /// <summary>狀態與轉移的標題同樣每個語系照自己的退回鏈組。</summary>
    [Fact]
    public async Task TransitionTitle_EachLocaleFallsBackAlongItsOwnChain()
    {
        await LocaleTestKit.InstallAsync(_rig.App, "ja", "日本語", "en-US");
        var v1 = JsonNode.Parse(Package)!;
        v1["formatVersion"] = AppPackageValidator.LocaleCodeFormatVersion;   // 套件文字帶自訂語系要這個格式版本起
        var module = v1["modules"]![0]!;
        module["name"] = JsonNode.Parse("""{ "zh-TW": "套件訂單", "en-US": "Package orders" }""");
        var options = module["blocks"]![0]!["fields"]![2]!["options"]!.AsArray();
        options[0]!["label"] = JsonNode.Parse("""{ "zh-TW": "大戶", "ja": "大口" }""");
        options.Add(JsonNode.Parse("""{ "code": "normal", "label": { "zh-TW": "一般", "ja": "通常" } }"""));
        v1["workflows"] = JsonNode.Parse("""
            [ { "module": "ord", "statusField": "kind", "initial": "normal", "states": [ { "option": "normal" }, { "option": "vip" } ],
                "transitions": [ { "from": "normal", "to": "vip", "groups": ["sales"] } ] } ]
            """);
        await _rig.ImportAsync(v1.ToJsonString());
        await _rig.OpenOkAsync(Id, new { groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "map", groupId = _rig.GroupId("sales-manager") } } });
        var next = v1.DeepClone();
        next["manifest"]!["version"] = "1.1.0";
        next["workflows"]![0]!["transitions"]!.AsArray().Add(JsonNode.Parse("""{ "from": "vip", "to": "normal", "groups": ["sales"] }"""));
        await ImportNewVersionAsync(next);

        var preview = await PreviewAsync(Id);

        Label(preview, "transition:ord:vip>normal", "ja").Should().Be("Package orders: 大口 → 通常");
        Label(preview, "transition:ord:vip>normal").Should().Be("套件訂單：大戶 → 一般");
    }

    /// <summary>貢獻到共用主檔的權限：模組在主檔上，名稱取主檔模組現在的名稱。</summary>
    [Fact]
    public async Task ContributionPermission_UsesMasterModuleName()
    {
        await _rig.OpenOkAsync("crm-sales", CrmMasterTests.CrmBody);
        long group = 0;
        _rig.Db(db =>
        {
            var app = db.Set<App>().Single(a => a.Key == "crm-sales");
            app.PackageVersion = "0.9.0";
            var module = db.Set<Module>().Single(m => m.Key == BuiltInMasterTests.Partner);
            module.NameI18n = Zh("客戶往來");
            var grants = db.Set<AppGrant>().Where(g => g.AppId == app.Id && g.ModuleId == module.Id).ToList();
            group = grants.Min(g => g.GroupId);
            db.Set<AppGrant>().RemoveRange(grants.Where(g => g.GroupId == group));
            db.Set<PermissionGroup>().Single(g => g.Id == group).NameI18n = Zh("客戶群組");
        });

        Label(await PreviewAsync("crm-sales"), $"permission:partner/partner:{group}").Should().Be("客戶往來：客戶群組");
    }
}
