using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 貢獻的 fieldAccess 收緊主檔基本欄位（共用主檔設計 §5.3「業務看不到進價」、§6）：來源記在 Dynamic_MasterFieldRestriction，
/// 有效值取所有來源最嚴；關閉保留、刪除只收回自己的；管理員的設定以管理員為準；匯出帶自己宣告的值；升版勾選才寫。
/// 測試套件 fa-lite-a、fa-lite-b 只在這裡用，都需要測試主檔 bp，群組都映射到既有群組「業務」（sales，成員 sales01）。
/// 收緊的對象是 bp 的基本欄位「電話」（phone）。
/// </summary>
[Trait("Category", "Postgres")]
public class MasterBaseFieldRestrictionTests : IDisposable
{
    private const string Partner = "master-bp-partner";
    private const string Phone = "bp/partner.phone";
    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private const string Read = """{ "read": true, "add": false, "edit": false, "delete": false, "printExport": false, "pricing": false, "approve": false }""";

    /// <summary>一份需要 bp 的使用者套件；accesses 是（群組代號, 存取）的基本欄位收緊，群組都對 bp 有讀取權。</summary>
    private static string Package(string id, string version, params (string Group, string? Access)[] groups)
    {
        var groupJson = string.Join(", ", groups.Select(g => $$"""{ "code": "{{g.Group}}", "name": { "zh-TW": "{{g.Group}}" } }"""));
        var permissions = string.Join(", ", groups.Select(g => $$"""{ "group": "{{g.Group}}", "scope": "all", "privileges": {{Read}} }"""));
        // 自己模組的權限只給第一個群組：同一份套件的兩個群組映射到同一個群組時，一般模組的權限列會撞鍵
        var modulePermission = $$"""{ "group": "{{groups[0].Group}}", "scope": "all", "privileges": {{Read}} }""";
        var access = string.Join(", ", groups.Where(g => g.Access is not null)
            .Select(g => $$"""{ "field": "{{Phone}}", "group": "{{g.Group}}", "access": "{{g.Access}}" }"""));
        return $$"""
            {
              "format": "formwright-app", "formatVersion": 6,
              "manifest": { "id": "{{id}}", "version": "{{version}}", "name": { "zh-TW": "{{id}}" },
                "requires": { "masters": [ { "id": "bp", "modules": ["partner"] } ] } },
              "groups": [ {{groupJson}} ],
              "modules": [ { "code": "note", "key": "{{id}}-note", "name": { "zh-TW": "筆記" }, "kind": "standalone", "titleField": "title",
                "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                  { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": {} } ] } ],
                "permissions": [ {{modulePermission}} ] } ],
              "contributions": [ {
                "master": "bp", "module": "partner",
                "block": { "code": "{{id.Replace("-", "")}}", "name": { "zh-TW": "{{id}}" } },
                "fields": [],
                "permissions": [ {{permissions}} ],
                "fieldAccess": [ {{access}} ]
              } ]
            }
            """;
    }

    private static string A(string? access = "hidden", string version = "1.0.0") => Package("fa-lite-a", version, ("ga", access));
    private static string B(string? access = null) => Package("fa-lite-b", "1.0.0", ("gb", access));

    private object BodyFor(params string[] groupCodes) => new
    {
        groupMap = groupCodes.ToDictionary(c => c, _ => (object)new { mode = "map", groupId = Sales }),
        masters = new Dictionary<string, object> { ["bp"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } } }
    };

    private long Sales => _rig.GroupId("sales");
    private long PhoneId => _rig.FieldId("bp", "partner.phone");

    private Task<JsonElement> OpenA(params string[] groups) => _rig.OpenOkAsync("fa-lite-a", BodyFor(groups.Length == 0 ? ["ga"] : groups));
    private Task<JsonElement> OpenB() => _rig.OpenOkAsync("fa-lite-b", BodyFor("gb"));

    private async Task<long> PartnerAsync()
    {
        var record = await _rig.CreateRecordAsync(_rig.Admin, Partner, new Dictionary<string, object>
        {
            [_rig.FieldKey("bp", "partner.name")] = "甲公司", [_rig.FieldKey("bp", "partner.phone")] = "02-1234-5678"
        });
        return record.GetProperty("id").GetInt64();
    }

    /// <summary>業務（sales01）讀這筆往來對象時看不看得到電話。</summary>
    private async Task<bool> SalesSeesPhoneAsync(long recordId)
    {
        var res = await _rig.App.AsUser("sales01").GetAsync($"{Base}/records/{recordId}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("values").TryGetProperty($"f_{PhoneId}", out _);
    }

    private FieldAccess? SalesAccess() => _rig.Db(db => db.Set<FieldPermission>()
        .Where(p => p.FieldId == PhoneId && p.GroupId == Sales).Select(p => (FieldAccess?)p.Access).SingleOrDefault());

    private List<string> Sources() => _rig.Db(db => db.Set<MasterFieldRestriction>().ToList()
        .Select(r => $"{r.SourceKind}:{(r.AppId is { } id ? db.Set<App>().Single(a => a.Id == id).Key : "-")}:{r.Access}").Order().ToList());

    private async Task ImportAsync(params string[] packages)
    {
        await _rig.ImportAsync(SharedMasterPackages.Bp);
        foreach (var p in packages) await _rig.ImportAsync(p);
    }

    /// <summary>管理員在權限頁把（電話, 業務）設成 access（null 表示拿掉），其餘照 GET 回來的原樣送回。</summary>
    private Task AdminSetsAsync(string? access) => AdminSetsAsync(PhoneId, access);

    private async Task AdminSetsAsync(long field, string? access)
    {
        var perms = JsonNode.Parse(await _rig.Admin.GetStringAsync($"{Base}/modules/{Partner}/permissions"))!;
        var fields = perms["fields"]!.AsArray();
        foreach (var f in fields.Where(f => f!["fieldId"]!.GetValue<long>() == field && f["groupId"]!.GetValue<long>() == Sales).ToList())
            fields.Remove(f);
        if (access is not null) fields.Add(new JsonObject { ["fieldId"] = field, ["groupId"] = Sales, ["access"] = access });
        var res = await _rig.Admin.PutAsync($"{Base}/modules/{Partner}/permissions",
            new StringContent(perms.ToJsonString(), Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task CloseAndDeleteAsync(string key)
    {
        await _rig.CloseOkAsync(key);
        var preview = await JsonOf(await _rig.Admin.DeleteAsync($"{SharedMasterRig.Apps}/{key}?purged=-1"));
        preview.GetProperty("canDelete").GetBoolean().Should().BeTrue(preview.ToString());
        var res = await _rig.Admin.DeleteAsync($"{SharedMasterRig.Apps}/{key}?purged={preview.GetProperty("purgedTotal").GetInt32()}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
    }

    [Fact]
    public async Task Open_HidesTheBaseField_ForTheMappedGroup()
    {
        await ImportAsync(A());
        await OpenA();
        var record = await PartnerAsync();

        (await SalesSeesPhoneAsync(record)).Should().BeFalse();
        (await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{record}"))).GetProperty("values").TryGetProperty($"f_{PhoneId}", out _)
            .Should().BeTrue("系統管理員照常看得到");
        SalesAccess().Should().Be(FieldAccess.Hidden);
        Sources().Should().Equal("App:fa-lite-a:Hidden");
        await _rig.AssertIntegrityAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task BothOpenOrders_StayHidden(int order)
    {
        await ImportAsync(A(), B());
        if (order == 0) { await OpenA(); await OpenB(); }
        else { await OpenB(); await OpenA(); }

        (await SalesSeesPhoneAsync(await PartnerAsync())).Should().BeFalse();
        SalesAccess().Should().Be(FieldAccess.Hidden);
        Sources().Should().Equal("App:fa-lite-a:Hidden");
    }

    [Fact]
    public async Task OnePackage_TwoGroupsMappedToOne_MergesToTheStrictest()
    {
        await ImportAsync(Package("fa-lite-a", "1.0.0", ("ga", "readOnly"), ("ga2", "hidden")));
        await OpenA("ga", "ga2");

        SalesAccess().Should().Be(FieldAccess.Hidden);
        Sources().Should().Equal("App:fa-lite-a:Hidden");
    }

    [Fact]
    public async Task Close_KeepsTheRestriction()
    {
        await ImportAsync(A(), B());
        await OpenB();
        await OpenA();
        var record = await PartnerAsync();
        await _rig.CloseOkAsync("fa-lite-a");

        (await SalesSeesPhoneAsync(record)).Should().BeFalse("收緊不因關閉而放寬");
        Sources().Should().Equal("App:fa-lite-a:Hidden");
        await _rig.ReopenOkAsync("fa-lite-a");
        (await SalesSeesPhoneAsync(record)).Should().BeFalse();
    }

    [Fact]
    public async Task Delete_ReleasesOnlyItsOwnRestriction()
    {
        await ImportAsync(A(), B());
        await OpenB();
        await OpenA();
        var record = await PartnerAsync();
        await CloseAndDeleteAsync("fa-lite-a");

        (await SalesSeesPhoneAsync(record)).Should().BeTrue();
        SalesAccess().Should().BeNull();
        Sources().Should().BeEmpty();
        await _rig.AssertIntegrityAsync();
    }

    [Fact]
    public async Task Delete_WhileAnotherPackageAlsoHides_StaysHidden()
    {
        await ImportAsync(A(), B("hidden"));
        await OpenA();
        await OpenB();
        var record = await PartnerAsync();
        await CloseAndDeleteAsync("fa-lite-a");

        (await SalesSeesPhoneAsync(record)).Should().BeFalse();
        Sources().Should().Equal("App:fa-lite-b:Hidden");
    }

    [Fact]
    public async Task Delete_KeepsTheAdminsEarlierRestriction()
    {
        await ImportAsync(A(), B());
        await OpenB();
        await AdminSetsAsync("readOnly");
        await OpenA();
        SalesAccess().Should().Be(FieldAccess.Hidden);
        Sources().Should().Equal("App:fa-lite-a:Hidden", "Manual:-:ReadOnly");

        await CloseAndDeleteAsync("fa-lite-a");
        SalesAccess().Should().Be(FieldAccess.ReadOnly);
        Sources().Should().Equal("Manual:-:ReadOnly");
    }

    [Fact]
    public async Task Delete_KeepsARestrictionTheAdminChanged()
    {
        await ImportAsync(A(), B());
        await OpenB();
        await OpenA();
        await AdminSetsAsync("readOnly");
        Sources().Should().Equal("Manual:-:ReadOnly");

        await CloseAndDeleteAsync("fa-lite-a");
        SalesAccess().Should().Be(FieldAccess.ReadOnly);
    }

    [Fact]
    public async Task Delete_KeepsAFieldTheAdminUnhid()
    {
        await ImportAsync(A(), B("hidden"));
        await OpenA();
        await OpenB();
        await AdminSetsAsync(null);
        Sources().Should().BeEmpty();
        var record = await PartnerAsync();

        await CloseAndDeleteAsync("fa-lite-a");
        (await SalesSeesPhoneAsync(record)).Should().BeTrue();
        SalesAccess().Should().BeNull();
    }

    [Fact]
    public async Task AdminSavingWithoutChanges_KeepsTheSources()
    {
        await ImportAsync(A());
        await OpenA();
        var perms = await _rig.Admin.GetStringAsync($"{Base}/modules/{Partner}/permissions");
        var res = await _rig.Admin.PutAsync($"{Base}/modules/{Partner}/permissions", new StringContent(perms, Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        Sources().Should().Equal("App:fa-lite-a:Hidden");
    }

    [Fact]
    public async Task Open_UnresolvableBaseField_Conflicts()
    {
        await ImportAsync(A(), B());
        await OpenB();
        var phone = PhoneId;
        (await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{phone}/status", new { status = "Inactive" })).EnsureSuccessStatusCode();
        var check = await JsonOf(await _rig.Admin.GetAsync($"{Base}/fields/{phone}/delete-check"));
        var del = await _rig.Admin.DeleteAsync($"{Base}/fields/{phone}?purged={check.GetProperty("purge").GetProperty("records").GetInt32()}");
        del.IsSuccessStatusCode.Should().BeTrue(await del.Content.ReadAsStringAsync());

        var res = await _rig.OpenAsync("fa-lite-a", BodyFor("ga"));
        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await res.Content.ReadAsStringAsync()).Should().Contain("unbound").And.Contain(Phone);
        _rig.StatusOf("fa-lite-a").Should().BeNull();
    }

    /// <summary>客戶把主檔的標題樣板改成「{名稱}（{電話}）」。</summary>
    private void TitleTemplateUsesPhone()
    {
        var name = _rig.FieldId("bp", "partner.name");
        var phone = PhoneId;
        // 區塊主體：運算式 lambda 會綁到只查詢、不存檔的 Func 多載
        _rig.Db(db => { db.Set<Module>().Single(m => m.Key == Partner).TitleTemplate = $"{{{name}}}（{{{phone}}}）"; });
    }

    [Fact]
    public async Task Open_FieldNowInTheMastersTitleTemplate_Conflicts()
    {
        await ImportAsync(A(), B());
        await OpenB();
        TitleTemplateUsesPhone();
        var record = await PartnerAsync();

        var res = await _rig.OpenAsync("fa-lite-a", BodyFor("ga"));
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("標題樣板");
        _rig.StatusOf("fa-lite-a").Should().BeNull();
        Sources().Should().BeEmpty();
        (await SalesSeesPhoneAsync(record)).Should().BeTrue();
    }

    private static JsonElement ContributionAccess(JsonElement package) =>
        package.GetProperty("contributions").EnumerateArray().Single(c => c.GetProperty("master").GetString() == "bp").GetProperty("fieldAccess");

    [Fact]
    public async Task Export_CarriesTheBaseFieldRestriction_AsAMasterSymbol()
    {
        await ImportAsync(A());
        await OpenA();

        var (package, _) = await _rig.ExportAsync("fa-lite-a");
        ContributionAccess(package).EnumerateArray()
            .Select(a => $"{a.GetProperty("field").GetString()}|{a.GetProperty("group").GetString()}|{a.GetProperty("access").GetString()}")
            .Should().ContainSingle().Which.Should().Be($"{Phone}|sales|hidden", "群組對應到既有群組時，匯出用那個群組的代號");
    }

    [Fact]
    public async Task Export_UsesItsOwnDeclaredAccess()
    {
        await ImportAsync(A("readOnly"), B("hidden"));
        await OpenA();
        await OpenB();
        SalesAccess().Should().Be(FieldAccess.Hidden);

        var (package, _) = await _rig.ExportAsync("fa-lite-a");
        ContributionAccess(package).EnumerateArray().Select(a => a.GetProperty("access").GetString()).Should().Equal("readOnly");

        using var fresh = new SharedMasterRig();
        await fresh.ImportAsync(SharedMasterPackages.Bp);
        await fresh.ImportAsync(package.GetRawText());
        var sales = fresh.GroupId("sales");
        await fresh.OpenOkAsync("fa-lite-a", new
        {
            groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "map", groupId = sales } },
            masters = new Dictionary<string, object> { ["bp"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } } }
        });
        var phone = fresh.FieldId("bp", "partner.phone");
        fresh.Db(db => db.Set<FieldPermission>().Single(p => p.FieldId == phone && p.GroupId == sales).Access).Should().Be(FieldAccess.ReadOnly);
    }

    // ---- 升版 ----

    private string RestrictionItem => $"fieldAccess:{Phone}:{Sales}";

    /// <summary>v1 只帶權限、v2 只對基本欄位加 Hidden；開 v1、匯入 v2，回傳預覽。</summary>
    private async Task<JsonElement> UpgradeToHiddenAsync()
    {
        await ImportAsync(A(access: null), B());
        await OpenB();
        await OpenA();
        var imported = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import",
            new StringContent(A("hidden", "1.1.0"), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/fa-lite-a/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private Task<HttpResponseMessage> ApplyAsync(JsonElement preview, params string[] items) =>
        _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/fa-lite-a/upgrade", new { token = preview.GetProperty("token").GetString(), items });

    private JsonElement ItemOf(JsonElement preview) =>
        preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == RestrictionItem);

    [Fact]
    public async Task Upgrade_AddsABaseFieldRestriction()
    {
        var preview = await UpgradeToHiddenAsync();
        var item = ItemOf(preview);
        item.GetProperty("applicable").GetBoolean().Should().BeTrue(item.ToString());
        item.GetProperty("defaultSelected").GetBoolean().Should().BeTrue(item.ToString());
        var record = await PartnerAsync();

        var res = await ApplyAsync(preview, RestrictionItem);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await SalesSeesPhoneAsync(record)).Should().BeFalse();
        Sources().Should().Equal("App:fa-lite-a:Hidden");
        await _rig.AssertIntegrityAsync();
    }

    [Fact]
    public async Task Upgrade_UncheckedRestriction_IsNotWritten()
    {
        var preview = await UpgradeToHiddenAsync();
        var record = await PartnerAsync();

        var res = await ApplyAsync(preview);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await SalesSeesPhoneAsync(record)).Should().BeTrue();
        Sources().Should().BeEmpty();
    }

    [Fact]
    public async Task Upgrade_RemovingTheRestriction_IsListedButNotApplicable()
    {
        await ImportAsync(A(), B());
        await OpenB();
        await OpenA();
        var imported = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import",
            new StringContent(A(null, "1.1.0"), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        var preview = await JsonOf(await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/fa-lite-a/upgrade/preview", new { }));

        ItemOf(preview).GetProperty("applicable").GetBoolean().Should().BeFalse("不放寬");
        var res = await ApplyAsync(preview);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        Sources().Should().Equal("App:fa-lite-a:Hidden");
    }

    [Fact]
    public async Task Upgrade_RestrictionOnATitleTemplateField_IsRejected()
    {
        var preview = await UpgradeToHiddenAsync();
        TitleTemplateUsesPhone();
        var record = await PartnerAsync();

        var res = await ApplyAsync(preview, RestrictionItem);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, text);
        text.Should().Contain("標題樣板", "是標題檢查擋下，不是預覽過期");
        Sources().Should().BeEmpty();
        (await SalesSeesPhoneAsync(record)).Should().BeTrue();
        _rig.Db(db => db.Set<App>().Single(a => a.Key == "fa-lite-a").PackageVersion).Should().Be("1.0.0", "整筆套用回滾");
    }

    /// <summary>升版前後：v1 帶 from、v2 帶 to（電話對業務），開 v1、匯入 v2，回傳預覽。</summary>
    private async Task<JsonElement> UpgradeAccessAsync(string from, string to)
    {
        await ImportAsync(A(from), B());
        await OpenB();
        await OpenA();
        var imported = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import",
            new StringContent(A(to, "1.1.0"), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/fa-lite-a/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    [Fact]
    public async Task Upgrade_ReadOnlyToHidden_CanBeApplied()
    {
        var preview = await UpgradeAccessAsync("readOnly", "hidden");
        Sources().Should().Equal("App:fa-lite-a:ReadOnly");
        SalesAccess().Should().Be(FieldAccess.ReadOnly);
        var item = ItemOf(preview);
        item.GetProperty("applicable").GetBoolean().Should().BeTrue(item.ToString());
        var record = await PartnerAsync();

        var res = await ApplyAsync(preview, RestrictionItem);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        Sources().Should().Equal("App:fa-lite-a:Hidden");
        SalesAccess().Should().Be(FieldAccess.Hidden);
        (await SalesSeesPhoneAsync(record)).Should().BeFalse();
        await _rig.AssertIntegrityAsync();
    }

    [Fact]
    public async Task Upgrade_HiddenToReadOnly_IsListedButNotApplicable()
    {
        var preview = await UpgradeAccessAsync("hidden", "readOnly");
        ItemOf(preview).GetProperty("applicable").GetBoolean().Should().BeFalse("不放寬");

        (await ApplyAsync(preview, RestrictionItem)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "不可套用的項目不能勾");
        var res = await ApplyAsync(preview);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        Sources().Should().Equal("App:fa-lite-a:Hidden");
        SalesAccess().Should().Be(FieldAccess.Hidden);
    }

    // ---- 孤兒欄位接回 ----

    /// <summary>fa-lite-a 的變體：貢獻自己帶一個欄位「成本」，基本欄位電話隱藏、自己的成本唯讀。</summary>
    private static string AWithOwnField(string access = "readOnly") => A().Replace("\"fields\": [],",
        "\"fields\": [ { \"code\": \"cost\", \"type\": \"text\", \"label\": { \"zh-TW\": \"成本\" }, \"config\": {} } ],")
        .Replace($$"""{ "field": "{{Phone}}", "group": "ga", "access": "hidden" }""",
            $$"""{ "field": "{{Phone}}", "group": "ga", "access": "hidden" }, { "field": "bp/partner.cost", "group": "ga", "access": "{{access}}" }""");

    [Fact]
    public async Task Reopen_WithAValuedOrphanAndABaseFieldRestriction_Works()
    {
        await ImportAsync(AWithOwnField(), B());
        await OpenB();
        await OpenA();
        var cost = _rig.FieldId("fa-lite-a", "bp/partner.cost");
        await _rig.CreateRecordAsync(_rig.Admin, Partner, new Dictionary<string, object>
        {
            [_rig.FieldKey("bp", "partner.name")] = "甲公司", [$"f_{cost}"] = "100"
        });
        await CloseAndDeleteAsync("fa-lite-a");
        _rig.Db(db => db.Set<FieldPermission>().Any(p => p.FieldId == cost && p.GroupId == Sales)).Should().BeTrue("有值的孤兒欄位保留欄位權限");

        await _rig.OpenOkAsync("fa-lite-a", BodyFor("ga"));
        _rig.FieldId("fa-lite-a", "bp/partner.cost").Should().Be(cost, "接回同一個欄位");
        _rig.Db(db => db.Set<FieldPermission>().Single(p => p.FieldId == cost && p.GroupId == Sales).Access).Should().Be(FieldAccess.ReadOnly);
        SalesAccess().Should().Be(FieldAccess.Hidden);
        Sources().Should().Equal("App:fa-lite-a:Hidden");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>接回的欄位已經有限制：和套件要的取最嚴，不會因為重新開啟而放寬（舊資料會露出來）。套件比較嚴時照套件。</summary>
    [Theory]
    [InlineData("hidden", "readOnly", FieldAccess.Hidden)]
    [InlineData("readOnly", "hidden", FieldAccess.Hidden)]
    [InlineData("readOnly", "readOnly", FieldAccess.ReadOnly)]
    public async Task Reopen_AnOrphanTheAdminRestricted_KeepsTheStrictest(string admin, string package, FieldAccess expected)
    {
        await ImportAsync(AWithOwnField(package), B());
        await OpenB();
        await OpenA();
        var cost = _rig.FieldId("fa-lite-a", "bp/partner.cost");
        await AdminSetsAsync(cost, admin);
        var record = (await _rig.CreateRecordAsync(_rig.Admin, Partner, new Dictionary<string, object>
        {
            [_rig.FieldKey("bp", "partner.name")] = "甲公司", [$"f_{cost}"] = "100"
        })).GetProperty("id").GetInt64();
        await CloseAndDeleteAsync("fa-lite-a");

        await _rig.OpenOkAsync("fa-lite-a", BodyFor("ga"));

        _rig.FieldId("fa-lite-a", "bp/partner.cost").Should().Be(cost, "接回同一個欄位");
        var res = await _rig.App.AsUser("sales01").GetAsync($"{Base}/records/{record}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("values").TryGetProperty($"f_{cost}", out _).Should().Be(expected == FieldAccess.ReadOnly);
        _rig.Db(db => db.Set<FieldPermission>().Single(p => p.FieldId == cost && p.GroupId == Sales).Access).Should().Be(expected);
        await _rig.AssertIntegrityAsync();
    }

    // ---- 跨兩個主檔模組：第二筆被標題守衛擋下 ----

    private const string ContactPartner = "ct/contact.partner";

    /// <summary>需要 bp 與 ct 的套件 fa-two：兩筆貢獻（先往來對象、再聯絡人），restrict 時各隱藏一個基本欄位（電話、公司）。</summary>
    private static string TwoMasters(string version, bool restrict)
    {
        string Contribution(string master, string module, string block, string field) => $$"""
            { "master": "{{master}}", "module": "{{module}}", "block": { "code": "{{block}}", "name": { "zh-TW": "{{block}}" } }, "fields": [],
              "permissions": [ { "group": "g", "scope": "all", "privileges": {{Read}} } ],
              "fieldAccess": [ {{(restrict ? $$"""{ "field": "{{field}}", "group": "g", "access": "hidden" }""" : "")}} ] }
            """;
        return $$"""
            {
              "format": "formwright-app", "formatVersion": 6,
              "manifest": { "id": "fa-two", "version": "{{version}}", "name": { "zh-TW": "fa-two" },
                "requires": { "masters": [ { "id": "bp", "modules": ["partner"] }, { "id": "ct", "modules": ["contact"] } ] } },
              "groups": [ { "code": "g", "name": { "zh-TW": "g" } } ],
              "modules": [ { "code": "note", "key": "fa-two-note", "name": { "zh-TW": "筆記" }, "kind": "standalone", "titleField": "title",
                "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                  { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": {} } ] } ],
                "permissions": [ { "group": "g", "scope": "all", "privileges": {{Read}} } ] } ],
              "contributions": [ {{Contribution("bp", "partner", "fatwop", Phone)}}, {{Contribution("ct", "contact", "fatwoc", ContactPartner)}} ]
            }
            """;
    }

    private object TwoBody() => new
    {
        groupMap = new Dictionary<string, object> { ["g"] = new { mode = "map", groupId = Sales } },
        masters = new Dictionary<string, object>
        {
            ["bp"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } },
            ["ct"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } }
        }
    };

    /// <summary>客戶把聯絡人的標題樣板改成「{姓名}（{公司}）」。</summary>
    private void ContactTitleUsesPartner()
    {
        var name = _rig.FieldId("ct", "contact.name");
        var partner = _rig.FieldId("ct", "contact.partner");
        _rig.Db(db => { db.Set<Module>().Single(m => m.Key == "master-ct-contact").TitleTemplate = $"{{{name}}}（{{{partner}}}）"; });
    }

    /// <summary>兩張權限表（欄位權限、收緊來源）逐列快照。</summary>
    private List<string> PermissionTables() => _rig.Db(db =>
        db.Set<FieldPermission>().ToList().Select(p => $"fp:{p.FieldId}:{p.GroupId}:{p.Access}")
            .Concat(db.Set<MasterFieldRestriction>().ToList().Select(r => $"mfr:{r.SourceKind}:{r.AppId}:{r.FieldId}:{r.GroupId}:{r.Access}"))
            .Order(StringComparer.Ordinal).ToList());

    [Fact]
    public async Task Open_SecondMasterModuleBlockedByItsTitleTemplate_Conflicts_AndWritesNothing()
    {
        await ImportAsync(SharedMasterPackages.Ct, SharedMasterPackages.ContactOnly, TwoMasters("1.0.0", restrict: true));
        await _rig.OpenOkAsync("cx");
        ContactTitleUsesPartner();
        var before = PermissionTables();

        var res = await _rig.OpenAsync("fa-two", TwoBody());
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, text + _rig.LastError());
        text.Should().Contain("標題樣板");
        _rig.StatusOf("fa-two").Should().BeNull();
        PermissionTables().Should().Equal(before);
    }

    [Fact]
    public async Task Upgrade_SecondMasterModuleBlockedByItsTitleTemplate_Conflicts_AndWritesNothing()
    {
        await ImportAsync(SharedMasterPackages.Ct, TwoMasters("1.0.0", restrict: false));
        await _rig.OpenOkAsync("fa-two", TwoBody());
        var imported = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import",
            new StringContent(TwoMasters("1.1.0", restrict: true), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        var preview = await JsonOf(await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/fa-two/upgrade/preview", new { }));
        var items = new[] { $"fieldAccess:{Phone}:{Sales}", $"fieldAccess:{ContactPartner}:{Sales}" };
        foreach (var id in items)
            preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id)
                .GetProperty("applicable").GetBoolean().Should().BeTrue(id);
        ContactTitleUsesPartner();
        var before = PermissionTables();

        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/fa-two/upgrade", new { token = preview.GetProperty("token").GetString(), items });
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, text + _rig.LastError());
        text.Should().Contain("標題樣板", "是標題守衛擋下，不是預覽過期");
        _rig.Db(db => db.Set<App>().Single(a => a.Key == "fa-two").PackageVersion).Should().Be("1.0.0", "整筆套用回滾");
        PermissionTables().Should().Equal(before);
    }

    [Fact]
    public async Task TitleGuardMessage_FollowsTheRequestLocale()
    {
        await ImportAsync(A(), B());
        await OpenB();
        TitleTemplateUsesPhone();

        var request = new HttpRequestMessage(HttpMethod.Post, $"{SharedMasterRig.Apps}/packages/fa-lite-a/open") { Content = JsonContent.Create(BodyFor("ga")) };
        request.Headers.Add("X-Locale", "en-US");
        var res = await _rig.Admin.SendAsync(request);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, text);
        text.Should().Contain("cannot be hidden").And.NotContain("標題樣板");
    }
}
