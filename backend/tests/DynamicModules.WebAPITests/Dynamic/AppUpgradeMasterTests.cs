using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 共用主檔一起更新（套件更新設計 §9.6.3，pkg1d2）：候選新版不帶客戶欄位（A68）、合併副本改寫（A49）、跨份相依（A47、A50）、勾選驗證（A69）。
/// 做法：開啟 CRM（自動開啟往來對象），把主檔的版號與基準改小，目錄版就是主檔的新版。
/// </summary>
[Trait("Category", "Postgres")]
public class AppUpgradeMasterTests
{
    private const string Partner = BuiltInMasterTests.Partner;
    private const string Older = "1.0.0";
    /// <summary>銷售積木包現版是 1.1.0，比它舊才有升級可看。</summary>
    private const string SalesOlder = "0.9.0";

    private static async Task<JsonElement> PreviewAsync(SharedMasterRig rig, string key = "crm", object? body = null)
    {
        var res = await rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{key}/upgrade/preview", body ?? new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static JsonElement MasterOf(JsonElement preview, string id = "partner") =>
        preview.GetProperty("masters").EnumerateArray().Single(m => m.GetProperty("id").GetString() == id);

    private static IEnumerable<string?> LabelsOf(JsonElement section) =>
        section.GetProperty("items").EnumerateArray()
            .Select(i => i.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.Object && l.TryGetProperty("zh-TW", out var t) ? t.GetString() : null);

    /// <summary>
    /// A68（T53）：主檔已開啟、客戶在設計器加了基本欄位再匯入主檔，之後內建往來對象出新版。
    /// 合併副本裡的客戶欄位不能進候選新版，否則被列成「新增」、套用時重建一份。
    /// </summary>
    [Fact]
    public async Task MergedCopy_CustomerFieldIsNotInTheCandidate_A68()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("crm", CrmMasterTests.CrmBody);
        await rig.AddDesignerFieldAsync(Partner, rig.BlockId("partner", "partner.main"), "text", "統編備註");
        await rig.ImportMergeOkAsync((await rig.ExportAsync("partner")).Package.GetRawText());
        MakeMasterOlder(rig);

        var master = MasterOf(await PreviewAsync(rig));
        LabelsOf(master).Should().NotContain("統編備註", "客戶自己加的欄位不是原廠新版的內容（T53）");
    }

    private const string OldThai = "เลขภาษีเก่า";

    /// <summary>
    /// 往來對象的舊版：版號 1.0.0、統一編號的泰文標籤是舊的（只有新版改）、少了「採購付款條件」（新版新增）。
    /// 基準 JSON 與資料庫一起改，CRM 自己沒有新版。
    /// </summary>
    private static void OlderPartner(SharedMasterRig rig) => rig.Db(db =>
    {
        var master = db.Set<App>().Single(a => a.Key == "partner");
        master.PackageVersion = Older;
        var bindings = db.Set<AppField>().Where(f => f.AppId == master.Id).ToList();
        var taxIdId = bindings.Single(b => b.Name == "partner.taxId").FieldId;
        var taxId = db.Set<Field>().Single(f => f.Id == taxIdId);
        taxId.LabelI18n = new DynamicModules.Domain.ValueObjects.I18nText(taxId.LabelI18n.Values.Where(v => v.Key != "th").Append(KeyValuePair.Create("th", OldThai)));
        var dropped = bindings.Single(b => b.Name == "partner.purchasePaymentTerms");
        var droppedId = dropped.FieldId;
        db.Set<Field>().Remove(db.Set<Field>().Single(f => f.Id == droppedId));
        db.Set<AppField>().Remove(dropped);
        var baseline = db.Set<AppBaseline>().Single(b => b.AppId == master.Id);
        var node = JsonNode.Parse(baseline.PackageJson)!;
        node["manifest"]!["version"] = Older;
        var fields = node["modules"]![0]!["blocks"]![0]!["fields"]!.AsArray();
        fields.Single(f => (string?)f!["code"] == "taxId")!["label"]!["th"] = OldThai;
        fields.Remove(fields.Single(f => (string?)f!["code"] == "purchasePaymentTerms"));
        baseline.PackageJson = node.ToJsonString();
    });

    private static Task<HttpResponseMessage> ApplyAsync(SharedMasterRig rig, JsonElement preview, string[] items, object masters, string app = "crm") =>
        rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{app}/upgrade",
            new { token = preview.GetProperty("token").GetString(), items, masters });

    private static string Category(JsonElement section, string id) =>
        section.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id).GetProperty("category").GetString()!;

    /// <summary>
    /// A46、A70（T55）：CRM 自己沒有新版、往來對象有新版。預覽只有 masters、可以套；套用後主檔版號與基準換新、沒勾的記進略過，
    /// CRM 的版號與基準不變，庫存的更新頁不再列往來對象；稽核兩筆 app.upgrade 同一個請求。
    /// </summary>
    [Fact]
    public async Task OnlyTheMasterHasANewVersion_AppliesTheMasterAlone_A46_A70()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("crm", CrmMasterTests.CrmBody);
        await rig.OpenOkAsync("inventory", new { groupMap = new Dictionary<string, object>() });
        var crmBaseline = rig.Db(db => db.Set<AppBaseline>().Single(b => b.AppId == db.Set<App>().Single(a => a.Key == "crm").Id).PackageJson);
        var crmVersion = rig.Db(db => db.Set<App>().Single(a => a.Key == "crm").PackageVersion);
        OlderPartner(rig);

        var preview = await PreviewAsync(rig);
        preview.GetProperty("canApply").GetBoolean().Should().BeTrue(preview.ToString());
        preview.GetProperty("items").GetArrayLength().Should().Be(0);
        preview.GetProperty("fromVersion").GetString().Should().Be(preview.GetProperty("toVersion").GetString());
        var master = MasterOf(preview);
        Category(master, "field:partner.taxId").Should().Be("newOnly");
        Category(master, "field:partner.purchasePaymentTerms").Should().Be("added");

        var res = await ApplyAsync(rig, preview, [], new Dictionary<string, string[]> { ["partner"] = ["field:partner.taxId"] });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("key").GetString().Should().Be("crm", "回 AppResponse（同開啟）");

        var builtIn = rig.App.Services.GetRequiredService<AppCatalog>().BuiltIns.Single(p => p.Manifest.Id == "partner").Manifest.Version;
        rig.Db(db => db.Set<App>().Single(a => a.Key == "partner").PackageVersion).Should().Be(builtIn);
        var partnerBaseline = rig.Db(db => db.Set<AppBaseline>().Single(b => b.AppId == db.Set<App>().Single(a => a.Key == "partner").Id));
        JsonNode.Parse(partnerBaseline.PackageJson)!["manifest"]!["version"]!.GetValue<string>().Should().Be(builtIn);
        partnerBaseline.SkippedJson.Should().Contain("field:partner.purchasePaymentTerms").And.NotContain("field:partner.taxId");
        var taxField = rig.Db(db => db.Set<AppField>().Single(x => x.Name == "partner.taxId").FieldId);
        rig.Db(db => db.Set<Field>().Single(f => f.Id == taxField).LabelI18n.Resolve("th"))
            .Should().NotBe(OldThai);
        rig.Db(db => db.Set<App>().Single(a => a.Key == "crm").PackageVersion).Should().Be(crmVersion);
        rig.Db(db => db.Set<AppBaseline>().Single(b => b.AppId == db.Set<App>().Single(a => a.Key == "crm").Id).PackageJson).Should().Be(crmBaseline);

        var inventory = await rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/inventory/upgrade/preview", new { });
        inventory.StatusCode.Should().Be(HttpStatusCode.Conflict, "主檔已前進，庫存的更新頁不再列往來對象");

        var audits = rig.Db(db => db.Set<AuditLogEntry>().Where(a => a.Action == "app.upgrade").ToList());
        audits.Should().HaveCount(2);
        audits.Select(a => a.RequestId).Distinct().Should().ContainSingle("同一個請求");
        string Text(string target) => System.Text.RegularExpressions.Regex.Unescape(audits.Single(a => a.TargetId == target).SummaryJson!);
        Text("crm").Should().Contain($"{crmVersion} → {crmVersion}", "CRM 那筆 from 等於 to").And.Contain("\"applied\":1", "只算主檔的套用數");
        Text("partner").Should().Contain($"{Older} → {builtIn}").And.Contain("field:partner.taxId", "主檔那筆帶逐項明細");
    }

    /// <summary>A69（T35）：masters 帶不在預覽裡的主檔 id、帶主檔裡不能套用的項目，都是 400，鍵照主檔分。</summary>
    [Fact]
    public async Task MastersBody_IsValidatedPerMaster_A69()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("crm", CrmMasterTests.CrmBody);
        OlderPartner(rig);
        // 客戶自己改了電話的繁中標籤：只有客戶改，不能勾
        rig.Db(db =>
        {
            var phoneId = db.Set<AppField>().Single(x => x.Name == "partner.phone").FieldId;
            var phone = db.Set<Field>().Single(f => f.Id == phoneId);
            phone.LabelI18n = new DynamicModules.Domain.ValueObjects.I18nText(phone.LabelI18n.Values.Where(v => v.Key != "zh-TW").Append(KeyValuePair.Create("zh-TW", "聯絡電話")));
        });
        var preview = await PreviewAsync(rig);
        Category(MasterOf(preview), "field:partner.phone").Should().Be("customerOnly");

        var unknown = await ApplyAsync(rig, preview, [], new Dictionary<string, string[]> { ["nope"] = [] });
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await unknown.Content.ReadAsStringAsync()).Should().Contain("masters.nope");
        var notApplicable = await ApplyAsync(rig, preview, [], new Dictionary<string, string[]> { ["partner"] = ["field:partner.phone"] });
        notApplicable.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await notApplicable.Content.ReadAsStringAsync()).Should().Contain("masters.partner.items.field:partner.phone");
        rig.Db(db => db.Set<App>().Single(a => a.Key == "partner").PackageVersion).Should().Be(Older, "400 不寫任何東西");
    }

    /// <summary>A48 後半（T26）：已經對應好的主檔群組代號不能在 masterGroupMap 改，400、鍵 masterGroupMap.&lt;主檔&gt;.&lt;代號&gt;。</summary>
    [Fact]
    public async Task MasterGroupMap_ChangingAMappedCode_Is400_A48()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("crm", CrmMasterTests.CrmBody);
        OlderPartner(rig);
        var mapped = rig.Db(db => db.Set<AppBaseline>().Single(b => b.AppId == db.Set<App>().Single(a => a.Key == "partner").Id).GroupMapJson);
        if (!mapped.Contains("\"steward\":null"))
        {
            var res = await rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/crm/upgrade/preview",
                new { masterGroupMap = new { partner = new Dictionary<string, object> { ["steward"] = new { mode = "create" } } } });
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await res.Content.ReadAsStringAsync()).Should().Contain("masterGroupMap.partner.steward");
        }
        else
        {
            // 開啟時略過的代號可以在新物件用得到時改；改成指向不存在的群組一樣 400
            var res = await rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/crm/upgrade/preview",
                new { masterGroupMap = new { partner = new Dictionary<string, object> { ["steward"] = new { mode = "map", groupId = 999999 } } } });
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await res.Content.ReadAsStringAsync()).Should().Contain("masterGroupMap.partner.steward");
        }
    }

    /// <summary>
    /// A3b：CRM 與庫存的更新頁都列出往來對象；甲在庫存頁套了主檔，乙用 CRM 頁的舊 token 套用 → 409 upgradeStale，主檔沒被再改。
    /// </summary>
    [Fact]
    public async Task MasterAppliedFromAnotherApp_OldTokenIsStale_A3b()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("crm", CrmMasterTests.CrmBody);
        await rig.OpenOkAsync("inventory", new { groupMap = new Dictionary<string, object>() });
        OlderPartner(rig);
        var crm = await PreviewAsync(rig);
        var inventory = await PreviewAsync(rig, "inventory");
        var applied = await rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/inventory/upgrade", new
        {
            token = inventory.GetProperty("token").GetString(), items = Array.Empty<string>(),
            masters = new Dictionary<string, string[]> { ["partner"] = ["field:partner.taxId"] }
        });
        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());

        var stale = await ApplyAsync(rig, crm, [], new Dictionary<string, string[]> { ["partner"] = ["field:partner.purchasePaymentTerms"] });
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        // CRM 自己沒有新版、主檔已前進：預覽本身已是「已是最新」，回 upgradeUnavailable（同 M5，畫面依代碼重新預覽、收起舊清單）；
        // CRM 自己也有新版時 token 不同，回 upgradeStale（tokenParts 涵蓋主檔）
        (await JsonOf(stale)).GetProperty("code").GetString().Should().Be("upgradeUnavailable");
        rig.Db(db => db.Set<AppField>().Any(f => f.Name == "partner.purchasePaymentTerms")).Should().BeFalse("409 不寫任何東西");
    }

    /// <summary>A48 前半：往來對象新版多一個群組代號，預覽 body 的 masterGroupMap 對應到既有群組，套用後主檔基準的 GroupMapJson 補上。</summary>
    [Fact]
    public async Task MasterGroupMap_NewCodeMapped_IsRecordedInTheBaseline_A48()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("crm", CrmMasterTests.CrmBody);
        OlderPartner(rig);
        // 舊版沒有 steward 這個群組代號：從主檔基準的對應拿掉，新版的它就是新代號
        rig.Db(db =>
        {
            var baseline = db.Set<AppBaseline>().Single(b => b.AppId == db.Set<App>().Single(a => a.Key == "partner").Id);
            var map = JsonSerializer.Deserialize<Dictionary<string, long?>>(baseline.GroupMapJson)!;
            map.Remove("steward");
            baseline.GroupMapJson = JsonSerializer.Serialize(map);
        });
        var target = rig.Db(db => db.Set<PermissionGroup>().OrderBy(g => g.Id).First().Id);
        var body = new { masterGroupMap = new { partner = new Dictionary<string, object> { ["steward"] = new { mode = "map", groupId = target } } } };
        var preview = await PreviewAsync(rig, body: body);
        MasterOf(preview).GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("code").GetString()).Should().Contain("steward");

        var res = await rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/crm/upgrade", new
        {
            token = preview.GetProperty("token").GetString(), items = Array.Empty<string>(),
            masters = new Dictionary<string, string[]> { ["partner"] = ["field:partner.taxId"] }, body.masterGroupMap
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var saved = rig.Db(db => db.Set<AppBaseline>().Single(b => b.AppId == db.Set<App>().Single(a => a.Key == "partner").Id).GroupMapJson);
        JsonSerializer.Deserialize<Dictionary<string, long?>>(saved)!["steward"].Should().Be(target);
    }

    /// <summary>
    /// A71（T56）：往來對象前進時略過了「地址」（SkippedJson 有它、客戶沒再動），之後 CRM 新版的報價單客戶欄位帶值用到地址，往來對象沒有新版。
    /// masters 只列出地址一項、上次略過、from 等於 to；只勾 CRM 的項目 400 缺主檔項目；兩個都勾成功，主檔版號與基準原文不變、略過紀錄拿掉地址。
    /// </summary>
    [Fact]
    public async Task SkippedMasterItem_NeededByTheApp_IsListedAndCanBeTakenBack_A71()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("sales", CrmMasterTests.SalesBody);
        const string Skip = "field:partner.address", Dep = "master:partner/field:partner.address";
        SkipAddress(rig);
        var partnerVersion = rig.Db(db => db.Set<App>().Single(a => a.Key == "partner").PackageVersion);
        var partnerBaseline = rig.Db(db => db.Set<AppBaseline>().Single(b => b.AppId == db.Set<App>().Single(a => a.Key == "partner").Id).PackageJson);

        var preview = await PreviewAsync(rig, "sales");
        var master = MasterOf(preview);
        master.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).Should().Equal(Skip);
        Category(master, Skip).Should().Be("skippedBefore");
        master.GetProperty("fromVersion").GetString().Should().Be(master.GetProperty("toVersion").GetString());
        var customerItem = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "field:quote.customer");
        customerItem.GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()).Should().Contain(Dep);

        var missing = await ApplyAsync(rig, preview, ["field:quote.customer"], new Dictionary<string, string[]>(), "sales");
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await missing.Content.ReadAsStringAsync()).Should().Contain(Dep);

        var res = await ApplyAsync(rig, preview, ["field:quote.customer"], new Dictionary<string, string[]> { ["partner"] = [Skip] }, "sales");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        rig.Db(db => db.Set<App>().Single(a => a.Key == "partner").PackageVersion).Should().Be(partnerVersion);
        var after = rig.Db(db => db.Set<AppBaseline>().Single(b => b.AppId == db.Set<App>().Single(a => a.Key == "partner").Id));
        after.PackageJson.Should().Be(partnerBaseline, "基準原文不變");
        after.SkippedJson.Should().NotContain(Skip);
        rig.Db(db => db.Set<AppField>().Any(f => f.Name == "partner.address")).Should().BeTrue("地址勾回、建好");
    }

    /// <summary>A71 的情境：往來對象前進時略過了「地址」（SkippedJson 有它、現況沒有），銷售舊版的報價單客戶欄位不帶地址（pb2 報價單從 CRM 搬到銷售）。</summary>
    private static void SkipAddress(SharedMasterRig rig)
    {
        const string Skip = "field:partner.address";
        rig.Db(db =>
        {
            var partner = db.Set<App>().Single(a => a.Key == "partner");
            var crm = db.Set<App>().Single(a => a.Key == "sales");
            var address = db.Set<AppField>().Single(f => f.AppId == partner.Id && f.Name == "partner.address");
            var addressId = address.FieldId;
            var customerId = db.Set<AppField>().Single(f => f.AppId == crm.Id && f.Name == "quote.customer").FieldId;
            var customer = db.Set<Field>().Single(f => f.Id == customerId);
            customer.Config = customer.Config with { Fill = customer.Config.Fill! with { Map = customer.Config.Fill.Map.Where(m => m.From != addressId).ToList() } };
            db.Set<AppField>().Remove(address);
            db.Set<Field>().Remove(db.Set<Field>().Single(f => f.Id == addressId));
            db.Set<AppBaseline>().Single(b => b.AppId == partner.Id).SkippedJson =
                JsonSerializer.Serialize(new[] { new { Id = Skip, Props = new Dictionary<string, object?> { ["type"] = new { Current = (string?)null, New = "text" } } } });
            crm.PackageVersion = SalesOlder;
            var baseline = db.Set<AppBaseline>().Single(b => b.AppId == crm.Id);
            var node = JsonNode.Parse(baseline.PackageJson)!;
            var map = node["modules"]!.AsArray().Single(m => (string?)m!["code"] == "quote")!["blocks"]!.AsArray()
                .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "customer")!["config"]!["fill"]!["map"]!.AsArray();
            map.Remove(map.Single(x => (string?)x!["from"] == "partner/partner.address"));
            baseline.PackageJson = node.ToJsonString();
        });
    }

    /// <summary>
    /// 審查 S3：A71 的情境，主檔基準沒記 steward 的對應（新代號、建議是建立新群組）。T56 的主檔段不列群組，套用時不能默默建群組。
    /// </summary>
    [Fact]
    public async Task SkippedOnlyMaster_DoesNotCreateGroups_S3()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("sales", CrmMasterTests.SalesBody);
        SkipAddress(rig);
        rig.Db(db =>
        {
            var baseline = db.Set<AppBaseline>().Single(b => b.AppId == db.Set<App>().Single(a => a.Key == "partner").Id);
            var map = JsonSerializer.Deserialize<Dictionary<string, long?>>(baseline.GroupMapJson)!;
            map.Remove("steward");
            baseline.GroupMapJson = JsonSerializer.Serialize(map);
            foreach (var g in db.Set<PermissionGroup>().Where(g => g.Key == "steward")) g.Key = "steward-old";
        });
        var groups = rig.Db(db => db.Set<PermissionGroup>().Count());
        var preview = await PreviewAsync(rig, "sales");
        MasterOf(preview).GetProperty("groups").GetArrayLength().Should().Be(0);

        var res = await ApplyAsync(rig, preview, ["field:quote.customer"], new Dictionary<string, string[]> { ["partner"] = ["field:partner.address"] }, "sales");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        rig.Db(db => db.Set<PermissionGroup>().Count()).Should().Be(groups, "畫面沒得選的群組不建");
    }

    /// <summary>
    /// A49、A68 後半（T38、T53）：往來對象有再匯入的合併副本（含客戶加的「統編備註」），以內建新版升級。套用後副本是「內建新版合併舊副本」、
    /// 版號新版，基準是同一份文字；主檔只有一個「統編備註」。刪除 CRM 與主檔後再開啟 CRM，客戶補的欄位還在。
    /// </summary>
    [Fact]
    public async Task MergedCopy_ApplyRewritesTheCopy_AndReopenKeepsTheCustomerField_A49_A68()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("crm", CrmMasterTests.CrmBody);
        await rig.AddDesignerFieldAsync(Partner, rig.BlockId("partner", "partner.main"), "text", "統編備註");
        await rig.ImportMergeOkAsync((await rig.ExportAsync("partner")).Package.GetRawText());
        MakeMasterOlder(rig);

        var preview = await PreviewAsync(rig);
        var res = await ApplyAsync(rig, preview, [], new Dictionary<string, string[]> { ["partner"] = [] });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        var builtIn = rig.App.Services.GetRequiredService<AppCatalog>().BuiltIns.Single(p => p.Manifest.Id == "partner").Manifest.Version;
        var copy = rig.Db(db => db.Set<AppPackage>().Single(p => p.Key == "partner"));
        copy.Version.Should().Be(builtIn);
        copy.Json.Should().Contain("統編備註", "副本是內建新版合併舊副本，客戶補的欄位留著");
        rig.Db(db => db.Set<AppBaseline>().Single(b => b.AppId == db.Set<App>().Single(a => a.Key == "partner").Id).PackageJson)
            .Should().Be(copy.Json, "基準與副本同一份文字，下次才不會比出假差異");
        CustomerFields(rig).Should().Be(1, "套用後主檔沒有重複欄位（A68）");

        // 刪除應用程式後主檔保持關閉；再刪主檔（聯絡人依賴往來對象，先刪），重新開啟 CRM 時往來對象照副本自動開啟
        await rig.CloseOkAsync("crm");
        foreach (var key in new[] { "crm", "contact", "partner" }) await rig.DeleteAppOkAsync(key);
        rig.StatusOf("partner").Should().BeNull();
        // 第一次開啟建的群組還在（刪除不移除群組），這次改成對應既有群組
        object Map(string key) => new { mode = "map", groupId = rig.GroupId(key) };
        await rig.OpenOkAsync("crm", new
        {
            groupMap = new Dictionary<string, object> { ["sales"] = Map("sales"), ["manager"] = Map("sales-manager") },
            masters = new Dictionary<string, object>
            {
                ["partner"] = new Dictionary<string, object> { ["steward"] = Map("ops-manager") },
                ["contact"] = new Dictionary<string, object> { ["steward"] = Map("ops-manager") }
            }
        });
        CustomerFields(rig).Should().Be(1, "重新開啟時照副本建回客戶補的欄位");
    }

    private static int CustomerFields(SharedMasterRig rig) =>
        rig.Blocks(Partner).SelectMany(b => b.Fields).Count(f => f.StartsWith("統編備註"));

    /// <summary>
    /// A47（T37、T43 第 5 點）：往來對象新版多一個基本欄位「地址」，CRM 新版的報價單客戶欄位帶值用到它。
    /// CRM 的那一項 dependsOn 寫 master:partner/field:partner.address；只勾 CRM 那一項 400 列出缺的主檔項目，兩個都勾成功。
    /// 內建 CRM 的報表都不引用主檔欄位，所以用欄位的帶值示範同一條相依（換算規則相同）。
    /// </summary>
    [Fact]
    public async Task AppItemNeedsANewMasterField_TickingOnlyTheAppItemIs400_A47()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("sales", CrmMasterTests.SalesBody);
        const string Added = "field:partner.address", Dep = "master:partner/field:partner.address";
        rig.Db(db =>
        {
            var partner = db.Set<App>().Single(a => a.Key == "partner");
            var crm = db.Set<App>().Single(a => a.Key == "sales");
            var address = db.Set<AppField>().Single(f => f.AppId == partner.Id && f.Name == "partner.address");
            var addressId = address.FieldId;
            var customerId = db.Set<AppField>().Single(f => f.AppId == crm.Id && f.Name == "quote.customer").FieldId;
            var customer = db.Set<Field>().Single(f => f.Id == customerId);
            customer.Config = customer.Config with { Fill = customer.Config.Fill! with { Map = customer.Config.Fill.Map.Where(m => m.From != addressId).ToList() } };
            db.Set<AppField>().Remove(address);
            db.Set<Field>().Remove(db.Set<Field>().Single(f => f.Id == addressId));
            partner.PackageVersion = Older;
            var partnerBaseline = db.Set<AppBaseline>().Single(b => b.AppId == partner.Id);
            var pn = JsonNode.Parse(partnerBaseline.PackageJson)!;
            pn["manifest"]!["version"] = Older;
            var fields = pn["modules"]![0]!["blocks"]![0]!["fields"]!.AsArray();
            fields.Remove(fields.Single(f => (string?)f!["code"] == "address"));
            partnerBaseline.PackageJson = pn.ToJsonString();
            crm.PackageVersion = SalesOlder;
            var baseline = db.Set<AppBaseline>().Single(b => b.AppId == crm.Id);
            var node = JsonNode.Parse(baseline.PackageJson)!;
            var map = node["modules"]!.AsArray().Single(m => (string?)m!["code"] == "quote")!["blocks"]!.AsArray()
                .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "customer")!["config"]!["fill"]!["map"]!.AsArray();
            map.Remove(map.Single(x => (string?)x!["from"] == "partner/partner.address"));
            baseline.PackageJson = node.ToJsonString();
        });

        var preview = await PreviewAsync(rig, "sales");
        Category(MasterOf(preview), Added).Should().Be("added");
        var customerItem = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "field:quote.customer");
        customerItem.GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()).Should().Contain(Dep);

        var missing = await ApplyAsync(rig, preview, ["field:quote.customer"], new Dictionary<string, string[]> { ["partner"] = [] }, "sales");
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await missing.Content.ReadAsStringAsync()).Should().Contain("items.field:quote.customer").And.Contain(Dep);
        rig.Db(db => db.Set<AppField>().Any(f => f.Name == "partner.address")).Should().BeFalse("400 不寫任何東西");

        var res = await ApplyAsync(rig, preview, ["field:quote.customer"], new Dictionary<string, string[]> { ["partner"] = [Added] }, "sales");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        rig.Db(db => db.Set<AppField>().Any(f => f.Name == "partner.address")).Should().BeTrue();
    }

    /// <summary>
    /// 兩份虛構主檔：甲（mq，組織 org：名稱、數量、兩倍＝數量×2 的公式）、乙（nq，需要甲；據點 site 的「組織」參照帶出甲的數量），
    /// 應用程式 uq 需要這兩份。給 A50 與 A69 第三格用。
    /// </summary>
    private const string Mq = """
        { "format": "formwright-app", "formatVersion": 6,
          "manifest": { "id": "mq", "kind": "master", "version": "1.0.0", "name": { "zh-TW": "測試組織" } },
          "groups": [ { "code": "steward", "name": { "zh-TW": "組織管理員" } } ],
          "modules": [ { "code": "org", "key": "master-mq-org", "name": { "zh-TW": "組織" }, "kind": "standalone", "titleField": "name", "section": "主檔", "extensible": true,
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
              { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } },
              { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 0 } },
              { "code": "double", "type": "formula", "label": { "zh-TW": "兩倍" }, "config": { "formula": "{qty} * 2", "resultType": "number", "scale": 0 } }
            ] } ],
            "permissions": [ { "group": "steward", "scope": "all", "privileges": { "read": true, "add": true, "edit": true, "delete": true, "printExport": true, "pricing": true, "approve": true } } ] } ] }
        """;

    private const string Nq = """
        { "format": "formwright-app", "formatVersion": 6,
          "manifest": { "id": "nq", "kind": "master", "version": "1.0.0", "name": { "zh-TW": "測試據點" },
            "requires": { "masters": [ { "id": "mq", "modules": ["org"] } ] } },
          "groups": [ { "code": "steward", "name": { "zh-TW": "據點管理員" } } ],
          "modules": [ { "code": "site", "key": "master-nq-site", "name": { "zh-TW": "據點" }, "kind": "standalone", "titleField": "name", "section": "主檔", "extensible": true,
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
              { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } },
              { "code": "org", "type": "reference", "label": { "zh-TW": "組織" },
                "config": { "onDelete": "restrict", "refTarget": { "kind": "module", "key": "org", "app": "mq" },
                  "fill": { "mode": "default", "map": [ { "from": "mq/org.qty", "to": "qty" } ] } } },
              { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 0 } }
            ] } ],
            "permissions": [ { "group": "steward", "scope": "all", "privileges": { "read": true, "add": true, "edit": true, "delete": true, "printExport": true, "pricing": true, "approve": true } } ] } ] }
        """;

    private const string Uq = """
        { "format": "formwright-app", "formatVersion": 6,
          "manifest": { "id": "uq", "version": "1.0.0", "name": { "zh-TW": "主檔相依測試" },
            "requires": { "masters": [ { "id": "mq", "modules": ["org"] }, { "id": "nq", "modules": ["site"] } ] } },
          "groups": [ { "code": "sales", "name": { "zh-TW": "業務" } } ],
          "modules": [ { "code": "memo", "key": "uq-memo", "name": { "zh-TW": "備忘" }, "kind": "standalone", "titleField": "title",
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [ { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": {} } ] } ],
            "permissions": [ { "group": "sales", "scope": "all", "privileges": { "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false } } ] } ] }
        """;

    /// <summary>
    /// 開啟 uq（自動開啟甲、乙），再把兩份主檔改成舊版：甲少「數量」與「兩倍」（新版新增，兩倍依賴數量），乙的「組織」沒有帶值（只有新版改，
    /// 帶值用到甲的數量）。資料庫與基準一起改，匯入的 1.0.0 就是兩份的新版。
    /// </summary>
    private static async Task<SharedMasterRig> ChainAsync()
    {
        var rig = new SharedMasterRig();
        foreach (var json in new[] { Mq, Nq, Uq }) await rig.ImportAsync(json);
        await rig.OpenOkAsync("uq", new
        {
            groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "map", groupId = rig.GroupId("sales") } },
            masters = new Dictionary<string, object>
            {
                ["mq"] = new Dictionary<string, object> { ["steward"] = new { mode = "map", groupId = rig.GroupId("ops-manager") } },
                ["nq"] = new Dictionary<string, object> { ["steward"] = new { mode = "map", groupId = rig.GroupId("ops-manager") } }
            }
        });
        rig.Db(db =>
        {
            var mq = db.Set<App>().Single(a => a.Key == "mq");
            var nq = db.Set<App>().Single(a => a.Key == "nq");
            var orgRef = db.Set<AppField>().Single(f => f.AppId == nq.Id && f.Name == "site.org").FieldId;
            var org = db.Set<Field>().Single(f => f.Id == orgRef);
            org.Config = org.Config with { Fill = null };
            foreach (var name in new[] { "org.double", "org.qty" })
            {
                var binding = db.Set<AppField>().Single(f => f.AppId == mq.Id && f.Name == name);
                var id = binding.FieldId;
                db.Set<AppField>().Remove(binding);
                db.Set<Field>().Remove(db.Set<Field>().Single(f => f.Id == id));
            }
            foreach (var (app, edit) in new (App, Action<JsonArray>)[]
            {
                (mq, fields => { foreach (var code in new[] { "qty", "double" }) fields.Remove(fields.Single(f => (string?)f!["code"] == code)); }),
                (nq, fields => fields.Single(f => (string?)f!["code"] == "org")!["config"]!.AsObject().Remove("fill"))
            })
            {
                app.PackageVersion = "0.9.0";
                var baseline = db.Set<AppBaseline>().Single(b => b.AppId == app.Id);
                var node = JsonNode.Parse(baseline.PackageJson)!;
                node["manifest"]!["version"] = "0.9.0";
                edit(node["modules"]![0]!["blocks"]![0]!["fields"]!.AsArray());
                baseline.PackageJson = node.ToJsonString();
            }
        });
        return rig;
    }

    private static Task<HttpResponseMessage> ApplyUqAsync(SharedMasterRig rig, JsonElement preview, object masters) =>
        rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/uq/upgrade",
            new { token = preview.GetProperty("token").GetString(), items = Array.Empty<string>(), masters });

    private static IEnumerable<string?> DependsOn(JsonElement section, string id) =>
        section.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id)
            .GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString());

    /// <summary>A69 第三格（T35）：主檔裡勾了「兩倍」卻沒勾它依賴的「數量」，400，鍵 masters.mq.items.field:org.double，訊息列出缺的項目。</summary>
    [Fact]
    public async Task MastersBody_MissingDependencyInsideAMaster_Is400_A69()
    {
        using var rig = await ChainAsync();
        var preview = await PreviewAsync(rig, "uq");
        DependsOn(MasterOf(preview, "mq"), "field:org.double").Should().Contain("field:org.qty");

        var res = await ApplyUqAsync(rig, preview, new Dictionary<string, string[]> { ["mq"] = ["field:org.double"], ["nq"] = [] });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var text = System.Text.RegularExpressions.Regex.Unescape(await res.Content.ReadAsStringAsync());
        text.Should().Contain("masters.mq.items.field:org.double").And.Contain("field:org.qty");
        rig.Db(db => db.Set<App>().Single(a => a.Key == "mq").PackageVersion).Should().Be("0.9.0", "400 不寫任何東西");
    }

    /// <summary>
    /// A50（§9.6.3 主檔之間、T37）：乙依賴甲、兩份都有新版，乙的「組織」帶值用到甲新版的「數量」。預覽甲排在乙前面，
    /// 乙那一項 dependsOn 指向 master:mq/field:org.qty；兩段都勾，套用成功、兩份版號都換新、乙的帶值接上甲的數量。
    /// </summary>
    [Fact]
    public async Task MasterDependsOnMaster_DependedOneFirst_AndCrossDependencyApplies_A50()
    {
        using var rig = await ChainAsync();
        var preview = await PreviewAsync(rig, "uq");
        preview.GetProperty("masters").EnumerateArray().Select(m => m.GetProperty("id").GetString()).Should().Equal("mq", "nq");
        DependsOn(MasterOf(preview, "nq"), "field:site.org").Should().Contain("master:mq/field:org.qty");

        var res = await ApplyUqAsync(rig, preview, new Dictionary<string, string[]>
        {
            ["mq"] = ["field:org.qty", "field:org.double"], ["nq"] = ["field:site.org"]
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        foreach (var key in new[] { "mq", "nq" })
            rig.Db(db => db.Set<App>().Single(a => a.Key == key).PackageVersion).Should().Be("1.0.0", key);
        var qty = rig.FieldId("mq", "org.qty");
        var orgRef = rig.FieldId("nq", "site.org");
        rig.Db(db => db.Set<Field>().Single(f => f.Id == orgRef).Config.Fill!.Map.Select(m => m.From)).Should().Contain(qty);
    }

    /// <summary>只需要甲（mq）的應用程式：讓甲維持開啟的「另一個使用者」。</summary>
    private const string Wq = """
        { "format": "formwright-app", "formatVersion": 6,
          "manifest": { "id": "wq", "version": "1.0.0", "name": { "zh-TW": "甲的使用者" },
            "requires": { "masters": [ { "id": "mq", "modules": ["org"] } ] } },
          "groups": [ { "code": "sales", "name": { "zh-TW": "業務" } } ],
          "modules": [ { "code": "note", "key": "wq-note", "name": { "zh-TW": "筆記" }, "kind": "standalone", "titleField": "title",
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [ { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": {} } ] } ],
            "permissions": [ { "group": "sales", "scope": "all", "privileges": { "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false } } ] } ] }
        """;

    /// <summary>
    /// 應用程式 vq：1.0.0 不用任何主檔；1.1.0 第一次用甲、對組織貢獻一個欄位。貢獻的權限給業務讀寫、給助理只新增不讀（審查 M2）。
    /// </summary>
    private static string Vq(string version, bool contributes)
    {
        var node = JsonNode.Parse("""
            { "format": "formwright-app", "formatVersion": 6,
              "manifest": { "id": "vq", "version": "1.0.0", "name": { "zh-TW": "貢獻測試" } },
              "groups": [ { "code": "sales", "name": { "zh-TW": "業務" } }, { "code": "clerk", "name": { "zh-TW": "助理" } } ],
              "modules": [ { "code": "memo", "key": "vq-memo", "name": { "zh-TW": "備忘" }, "kind": "standalone", "titleField": "title",
                "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [ { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": {} } ] } ],
                "permissions": [ { "group": "sales", "scope": "all", "privileges": { "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false } } ] } ] }
            """)!;
        node["manifest"]!["version"] = version;
        if (!contributes) return node.ToJsonString();
        node["manifest"]!["requires"] = JsonNode.Parse("""{ "masters": [ { "id": "mq", "modules": ["org"] } ] }""");
        node["contributions"] = JsonNode.Parse("""
            [ { "master": "mq", "module": "org", "block": { "code": "vq", "name": { "zh-TW": "貢獻區" } },
                "fields": [ { "code": "grade", "type": "text", "label": { "zh-TW": "等級" }, "config": {} } ],
                "permissions": [
                  { "group": "sales", "scope": "all", "privileges": { "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false } },
                  { "group": "clerk", "scope": "all", "privileges": { "read": false, "add": true, "edit": false, "delete": false, "printExport": false, "pricing": false, "approve": false } } ] } ]
            """);
        return node.ToJsonString();
    }

    /// <summary>甲由 wq 使用而開著；vq 1.0.0 開啟後匯入 1.1.0（第一次對甲貢獻），回傳 vq 的預覽。</summary>
    private static async Task<(SharedMasterRig Rig, JsonElement Preview)> FirstContributionAsync()
    {
        var rig = new SharedMasterRig();
        foreach (var json in new[] { Mq, Wq, Vq("1.0.0", false) }) await rig.ImportAsync(json);
        object Map(string key) => new { mode = "map", groupId = rig.GroupId(key) };
        await rig.OpenOkAsync("wq", new
        {
            groupMap = new Dictionary<string, object> { ["sales"] = Map("sales") },
            masters = new Dictionary<string, object> { ["mq"] = new Dictionary<string, object> { ["steward"] = Map("ops-manager") } }
        });
        await rig.OpenOkAsync("vq", new { groupMap = new Dictionary<string, object> { ["sales"] = Map("sales"), ["clerk"] = Map("ops-manager") } });
        var imported = await rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import",
            new StringContent(Vq("1.1.0", true), System.Text.Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        return (rig, await PreviewAsync(rig, "vq"));
    }

    /// <summary>
    /// 審查 M1：新版第一次用到已開啟的主檔甲（新貢獻）。套用後要記 vq → 甲的使用關係：wq 關閉後甲仍開著（vq 還在用），vq 的匯出帶這份貢獻。
    /// </summary>
    [Fact]
    public async Task NewVersionFirstUsesAnOpenMaster_RecordsTheUse_M1()
    {
        var (rig, preview) = await FirstContributionAsync();
        using var _ = rig;
        preview.GetProperty("canApply").GetBoolean().Should().BeTrue(preview.ToString());
        var res = await rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/vq/upgrade",
            new { token = preview.GetProperty("token").GetString(), items = new[] { "contribution:mq/org" } });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        rig.Db(db => db.Set<AppMasterUse>().Any(u => u.AppId == db.Set<App>().Single(a => a.Key == "vq").Id
            && u.MasterAppId == db.Set<App>().Single(a => a.Key == "mq").Id)).Should().BeTrue("套用時補記使用關係（同開啟）");
        await rig.CloseOkAsync("wq");
        rig.StatusOf("mq").Should().Be(AppStatus.Open, "vq 還在用甲");
        var (package, _) = await rig.ExportAsync("vq");
        package.GetProperty("contributions").EnumerateArray().Select(c => c.GetProperty("master").GetString()).Should().Contain("mq");
        await rig.AssertIntegrityAsync();
    }

    /// <summary>
    /// 審查 M2：貢獻欄位的「可看見」，預覽列出的群組要和套用後 FieldGrant 的群組一樣（對應得到的群組全部可看見，同開啟）；
    /// 助理只有新增、沒有讀取權，也算在內。
    /// </summary>
    [Fact]
    public async Task ContributionVisibility_PreviewMatchesApply_M2()
    {
        var (rig, preview) = await FirstContributionAsync();
        using var _ = rig;
        var item = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "contribution:mq/org");
        var shown = item.GetProperty("attachedPermissions").EnumerateArray().Where(a => a.GetProperty("effect").GetString() == "visible")
            .Select(a => a.GetProperty("groupId").GetInt64()).ToHashSet();
        var res = await rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/vq/upgrade",
            new { token = preview.GetProperty("token").GetString(), items = new[] { "contribution:mq/org" } });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        var grade = rig.FieldId("vq", "mq/org.grade");
        var granted = rig.Db(db => db.Set<FieldGrant>().Where(g => g.FieldId == grade).Select(g => g.GroupId).ToHashSet());
        shown.Should().BeEquivalentTo(granted);
        granted.Should().Contain(rig.GroupId("ops-manager"), "助理沒有讀取權，對應到的群組仍可看見（同開啟）");
    }

    /// <summary>
    /// 審查 S1 情境 A：往來對象有新版，客戶刪了「地址」（customerDeleted，預設不勾）；CRM 新版的報價單客戶欄位帶值用到地址。
    /// CRM 那一項依賴預設不勾的主檔項目，預設也不勾（照預設直接套用才不會 400）。
    /// </summary>
    [Fact]
    public async Task AppItemNeedsADefaultOffMasterItem_IsDefaultOffToo_S1()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("sales", CrmMasterTests.SalesBody);
        rig.Db(db =>
        {
            var partner = db.Set<App>().Single(a => a.Key == "partner");
            var crm = db.Set<App>().Single(a => a.Key == "sales");
            var address = db.Set<AppField>().Single(f => f.AppId == partner.Id && f.Name == "partner.address");
            var addressId = address.FieldId;
            var customerId = db.Set<AppField>().Single(f => f.AppId == crm.Id && f.Name == "quote.customer").FieldId;
            var customer = db.Set<Field>().Single(f => f.Id == customerId);
            customer.Config = customer.Config with { Fill = customer.Config.Fill! with { Map = customer.Config.Fill.Map.Where(m => m.From != addressId).ToList() } };
            db.Set<AppField>().Remove(address);
            db.Set<Field>().Remove(db.Set<Field>().Single(f => f.Id == addressId));
            partner.PackageVersion = Older;
            var partnerBaseline = db.Set<AppBaseline>().Single(b => b.AppId == partner.Id);
            var pn = JsonNode.Parse(partnerBaseline.PackageJson)!;
            pn["manifest"]!["version"] = Older;
            partnerBaseline.PackageJson = pn.ToJsonString();
            crm.PackageVersion = SalesOlder;
            var baseline = db.Set<AppBaseline>().Single(b => b.AppId == crm.Id);
            var node = JsonNode.Parse(baseline.PackageJson)!;
            var map = node["modules"]!.AsArray().Single(m => (string?)m!["code"] == "quote")!["blocks"]!.AsArray()
                .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "customer")!["config"]!["fill"]!["map"]!.AsArray();
            map.Remove(map.Single(x => (string?)x!["from"] == "partner/partner.address"));
            baseline.PackageJson = node.ToJsonString();
        });

        var preview = await PreviewAsync(rig, "sales");
        var address = MasterOf(preview).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "field:partner.address");
        address.GetProperty("category").GetString().Should().Be("customerDeleted");
        address.GetProperty("defaultSelected").GetBoolean().Should().BeFalse();
        var customer = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "field:quote.customer");
        customer.GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()).Should().Contain("master:partner/field:partner.address");
        customer.GetProperty("defaultSelected").GetBoolean().Should().BeFalse("依賴預設不勾的主檔項目");
    }

    /// <summary>同一應用程式內的相依（#101）：備忘的「組織」參照帶值用到同一份套件的組織「傳真」。</summary>
    private const string Ui = """
        { "format": "formwright-app", "formatVersion": 6,
          "manifest": { "id": "ui", "version": "1.1.0", "name": { "zh-TW": "內部相依測試" } },
          "groups": [ { "code": "sales", "name": { "zh-TW": "業務" } } ],
          "modules": [
            { "code": "org", "key": "ui-org", "name": { "zh-TW": "組織" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": {} },
                { "code": "fax", "type": "text", "label": { "zh-TW": "傳真" }, "config": {} } ] } ],
              "permissions": [ { "group": "sales", "scope": "all", "privileges": { "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false } } ] },
            { "code": "memo", "key": "ui-memo", "name": { "zh-TW": "備忘" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": {} },
                { "code": "org", "type": "reference", "label": { "zh-TW": "組織" },
                  "config": { "onDelete": "restrict", "refTarget": { "kind": "module", "key": "org" },
                    "fill": { "mode": "default", "map": [ { "from": "org.fax", "to": "fax" } ] } } },
                { "code": "fax", "type": "text", "label": { "zh-TW": "傳真" }, "config": {} } ] } ],
              "permissions": [ { "group": "sales", "scope": "all", "privileges": { "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false } } ] } ] }
        """;

    /// <summary>
    /// #101：同一應用程式內，客戶刪了「傳真」（customerDeleted，預設不勾），新版備忘的組織參照帶值用到它。
    /// 備忘那一項依賴預設不勾的項目，預設也不勾；照預設直接套用要成功（不是 400）。
    /// </summary>
    [Fact]
    public async Task AppItemNeedsADefaultOffItemOfTheSameApp_IsDefaultOffToo_Issue101()
    {
        using var rig = new SharedMasterRig();
        await rig.ImportAsync(Ui);
        await rig.OpenOkAsync("ui", new { groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "map", groupId = rig.GroupId("sales-manager") } } });
        rig.Db(db =>
        {
            var ui = db.Set<App>().Single(a => a.Key == "ui");
            var fax = db.Set<AppField>().Single(f => f.AppId == ui.Id && f.Name == "org.fax");
            var orgRef = db.Set<AppField>().Single(f => f.AppId == ui.Id && f.Name == "memo.org").FieldId;
            var field = db.Set<Field>().Single(f => f.Id == orgRef);
            field.Config = field.Config with { Fill = field.Config.Fill! with { Map = field.Config.Fill.Map.Where(m => m.From != fax.FieldId).ToList() } };
            db.Set<AppField>().Remove(fax);
            db.Set<Field>().Remove(db.Set<Field>().Single(f => f.Id == fax.FieldId));
            ui.PackageVersion = Older;
            var baseline = db.Set<AppBaseline>().Single(b => b.AppId == ui.Id);
            var node = JsonNode.Parse(baseline.PackageJson)!;
            node["manifest"]!["version"] = Older;
            var map = node["modules"]!.AsArray().Single(m => (string?)m!["code"] == "memo")!["blocks"]!.AsArray()
                .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "org")!["config"]!["fill"]!["map"]!.AsArray();
            map.Remove(map.Single(x => (string?)x!["from"] == "org.fax"));
            baseline.PackageJson = node.ToJsonString();
        });

        var preview = await PreviewAsync(rig, "ui");
        var items = preview.GetProperty("items").EnumerateArray().ToList();
        var fax2 = items.Single(i => i.GetProperty("id").GetString() == "field:org.fax");
        fax2.GetProperty("category").GetString().Should().Be("customerDeleted");
        fax2.GetProperty("defaultSelected").GetBoolean().Should().BeFalse();
        var memo = items.Single(i => i.GetProperty("id").GetString() == "field:memo.org");
        memo.GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()).Should().Contain("field:org.fax");
        memo.GetProperty("defaultSelected").GetBoolean().Should().BeFalse("依賴預設不勾的項目");
        var defaults = items.Where(i => i.GetProperty("defaultSelected").GetBoolean()).Select(i => i.GetProperty("id").GetString()!).ToArray();
        var res = await rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/ui/upgrade", new { token = preview.GetProperty("token").GetString(), items = defaults });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>甲'（mx）：組織有基本資料與「延伸」兩個區塊，延伸區塊放「傳真」。</summary>
    private const string Mx = """
        { "format": "formwright-app", "formatVersion": 6,
          "manifest": { "id": "mx", "kind": "master", "version": "1.0.0", "name": { "zh-TW": "測試組織乙" } },
          "groups": [ { "code": "steward", "name": { "zh-TW": "組織管理員" } } ],
          "modules": [ { "code": "org", "key": "master-mx-org", "name": { "zh-TW": "組織" }, "kind": "standalone", "titleField": "name", "section": "主檔", "extensible": true,
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [ { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] },
                        { "code": "extra", "label": { "zh-TW": "延伸" }, "fields": [ { "code": "fax", "type": "text", "label": { "zh-TW": "傳真" }, "config": {} } ] } ],
            "permissions": [ { "group": "steward", "scope": "all", "privileges": { "read": true, "add": true, "edit": true, "delete": true, "printExport": true, "pricing": true, "approve": true } } ] } ] }
        """;

    /// <summary>用 mx 的應用程式：備忘的「組織」參照帶出 mx 的傳真。</summary>
    private const string Ux = """
        { "format": "formwright-app", "formatVersion": 6,
          "manifest": { "id": "ux", "version": "1.0.0", "name": { "zh-TW": "隱藏子項目測試" },
            "requires": { "masters": [ { "id": "mx", "modules": ["org"] } ] } },
          "groups": [ { "code": "sales", "name": { "zh-TW": "業務" } } ],
          "modules": [ { "code": "memo", "key": "ux-memo", "name": { "zh-TW": "備忘" }, "kind": "standalone", "titleField": "title",
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
              { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": {} },
              { "code": "org", "type": "reference", "label": { "zh-TW": "組織" },
                "config": { "onDelete": "restrict", "refTarget": { "kind": "module", "key": "org", "app": "mx" },
                  "fill": { "mode": "default", "map": [ { "from": "mx/org.fax", "to": "fax" } ] } } },
              { "code": "fax", "type": "text", "label": { "zh-TW": "傳真" }, "config": {} } ] } ],
            "permissions": [ { "group": "sales", "scope": "all", "privileges": { "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false } } ] } ] }
        """;

    /// <summary>
    /// 審查 S2：mx 新版多一個「延伸」區塊（傳真放在裡面，隨新區塊建、不另列），ux 新版的組織參照帶值用到傳真。
    /// ux 那一項要依賴 master:mx/block:org.extra；只勾 ux 那一項 400，兩個都勾成功。
    /// </summary>
    [Fact]
    public async Task AppItemNeedsAFieldInsideANewMasterBlock_DependsOnTheBlock_S2()
    {
        using var rig = new SharedMasterRig();
        foreach (var json in new[] { Mx, Ux }) await rig.ImportAsync(json);
        await rig.OpenOkAsync("ux", new
        {
            groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "map", groupId = rig.GroupId("sales") } },
            masters = new Dictionary<string, object> { ["mx"] = new Dictionary<string, object> { ["steward"] = new { mode = "map", groupId = rig.GroupId("ops-manager") } } }
        });
        rig.Db(db =>
        {
            var mx = db.Set<App>().Single(a => a.Key == "mx");
            var ux = db.Set<App>().Single(a => a.Key == "ux");
            var orgRef = db.Set<AppField>().Single(f => f.AppId == ux.Id && f.Name == "memo.org").FieldId;
            var org = db.Set<Field>().Single(f => f.Id == orgRef);
            org.Config = org.Config with { Fill = null };
            var fax = db.Set<AppField>().Single(f => f.AppId == mx.Id && f.Name == "org.fax");
            var faxId = fax.FieldId;
            db.Set<AppField>().Remove(fax);
            db.Set<Field>().Remove(db.Set<Field>().Single(f => f.Id == faxId));
            var block = db.Set<AppBlock>().Single(b => b.AppId == mx.Id && b.Name == "org.extra");
            var blockId = block.BlockId;
            db.Set<AppBlock>().Remove(block);
            db.Set<Block>().Remove(db.Set<Block>().Single(b => b.Id == blockId));
            foreach (var (app, edit) in new (App, Action<JsonNode>)[]
            {
                (mx, p => p["modules"]![0]!["blocks"]!.AsArray().RemoveAt(1)),
                (ux, p => p["modules"]![0]!["blocks"]![0]!["fields"]!.AsArray().Single(f => (string?)f!["code"] == "org")!["config"]!.AsObject().Remove("fill"))
            })
            {
                app.PackageVersion = "0.9.0";
                var baseline = db.Set<AppBaseline>().Single(b => b.AppId == app.Id);
                var node = JsonNode.Parse(baseline.PackageJson)!;
                node["manifest"]!["version"] = "0.9.0";
                edit(node);
                baseline.PackageJson = node.ToJsonString();
            }
        });

        var preview = await PreviewAsync(rig, "ux");
        MasterOf(preview, "mx").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).Should().Contain("block:org.extra").And.NotContain("field:org.fax");
        const string Dep = "master:mx/block:org.extra";
        var item = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "field:memo.org");
        item.GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()).Should().Contain(Dep);

        Task<HttpResponseMessage> Apply(string[] masterItems) => rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/ux/upgrade", new
        {
            token = preview.GetProperty("token").GetString(), items = new[] { "field:memo.org" },
            masters = new Dictionary<string, string[]> { ["mx"] = masterItems }
        });
        var missing = await Apply([]);
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await missing.Content.ReadAsStringAsync()).Should().Contain(Dep);
        var res = await Apply(["block:org.extra"]);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var faxField = rig.FieldId("mx", "org.fax");
        rig.Db(db => db.Set<Field>().Single(f => f.Id == rig.FieldId("ux", "memo.org")).Config.Fill!.Map.Select(m => m.From)).Should().Contain(faxField);
    }

    /// <summary>銷售的三個群組照 SalesBody 建，但銷售查詢對到示範群組（planner01 在裡面），才能用它的帳號看欄位。</summary>
    private static object SalesWithViewer(SharedMasterRig rig) => new
    {
        groupMap = new Dictionary<string, object>
        {
            ["sales"] = new { mode = "create" }, ["manager"] = new { mode = "create" },
            ["viewer"] = new { mode = "map", groupId = rig.GroupId("inv-viewer") }
        },
        masters = new Dictionary<string, object>
        {
            ["partner"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } },
            ["contact"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } },
            ["item"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } }
        }
    };

    private static string[] Applicable(JsonElement section) => section.GetProperty("items").EnumerateArray()
        .Where(i => i.GetProperty("applicable").GetBoolean()).Select(i => i.GetProperty("id").GetString()!).ToArray();

    /// <summary>銷售升級頁勾所有可勾的項目（含往來對象）套用。</summary>
    private static async Task UpgradeSalesAsync(SharedMasterRig rig)
    {
        var preview = await PreviewAsync(rig, "sales");
        var res = await ApplyAsync(rig, preview, Applicable(preview),
            new Dictionary<string, string[]> { ["partner"] = Applicable(MasterOf(preview)) }, "sales");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + rig.LastError());
    }

    private static async Task SetPartnerAsync(SharedMasterRig rig, long id, Dictionary<string, object> values)
    {
        var current = await JsonOf(await rig.Admin.GetAsync($"{Base}/records/{id}"));
        var res = await rig.Admin.PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = current.GetProperty("rowVersion").GetString() });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + rig.LastError());
    }

    private static async Task<JsonElement> PartnerValuesAsync(HttpClient c, long id)
    {
        var res = await c.GetAsync($"{Base}/records/{id}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("values");
    }

    /// <summary>
    /// PWB-09（#161）：網站從銷售的貢獻升成往來對象基本欄位。舊版（partner 1.0.1、sales 1.2.0）升上來，
    /// 基本欄位新增網站；銷售原本那個「網站」照「只新增不刪除」列成新版移除、不能勾、套用後保留，
    /// 舊值與舊的欄位權限（銷售查詢看不到）都不動，值不搬到基本欄位。
    /// </summary>
    [Fact]
    public async Task WebsiteMovedFromSalesToThePartner_PWB09()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("sales", SalesWithViewer(rig));
        WebsiteContributedBySales(rig);
        var viewer = rig.App.AsUser("planner01");
        var customer = await PartnerAsync(rig.Admin, "晨曦機械");
        var oldWebsite = rig.FieldKey("sales", "partner/partner.website");
        var credit = rig.FieldKey("sales", "partner/partner.creditLevel");
        var module = await JsonOf(await rig.Admin.GetAsync($"{Base}/modules/{Partner}"));
        var levelA = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("key").GetString() == credit).GetProperty("options")[0].GetProperty("value").GetString()!;
        await SetPartnerAsync(rig, customer, new() { [oldWebsite] = "https://old.example.test", [credit] = levelA });
        var before = await PartnerValuesAsync(viewer, customer);
        before.TryGetProperty(oldWebsite, out _).Should().BeFalse("舊版的銷售查詢看不到網站");
        before.TryGetProperty(credit, out _).Should().BeFalse();

        var preview = await PreviewAsync(rig, "sales");
        preview.GetProperty("toVersion").GetString().Should().Be("3.4.0");   // 內建銷售目前版（s3c4）
        var master = MasterOf(preview);
        (master.GetProperty("fromVersion").GetString(), master.GetProperty("toVersion").GetString()).Should().Be(("1.0.1", "1.2.0"));
        Category(master, "field:partner.website").Should().Be("added");
        Category(preview, "field:partner/partner.website").Should().Be("removedInNew");
        await UpgradeSalesAsync(rig);

        var blocks = rig.Blocks(Partner);
        blocks.Select(b => b.Block).Should().Equal("基本資料", "銷售");
        blocks[0].Fields.Should().Contain("網站:Url:Active");
        blocks[1].Fields.Should().BeEquivalentTo(["信用等級:Enum:Active", "超交容許 %:Percent:Active", "預設銷項稅別:Reference:Active", "預設銷售幣別:Reference:Active", "網站:Url:Active"],
            "新版移除的欄位只列出、不刪（套件更新設計 Q4）");
        rig.Db(db => db.Set<App>().Single(a => a.Key == "partner").PackageVersion).Should().Be("1.2.0");
        rig.Db(db => db.Set<App>().Single(a => a.Key == "sales").PackageVersion).Should().Be("3.4.0");
        await rig.AssertIntegrityAsync();

        var website = rig.FieldKey("partner", "partner.website");
        var kept = await PartnerValuesAsync(rig.Admin, customer);
        kept.GetProperty(oldWebsite).GetString().Should().Be("https://old.example.test", "舊值保留");
        (kept.TryGetProperty(website, out var moved) && moved.ValueKind != JsonValueKind.Null).Should().BeFalse("舊值不搬到基本欄位");
        await SetPartnerAsync(rig, customer, new() { [website] = "https://new.example.test" });
        var seen = await PartnerValuesAsync(viewer, customer);
        seen.GetProperty(website).GetString().Should().Be("https://new.example.test");
        seen.TryGetProperty(oldWebsite, out _).Should().BeFalse("舊欄位照原本的權限");
        seen.TryGetProperty(credit, out _).Should().BeFalse("銷售查詢仍看不到信用等級");
    }

    /// <summary>
    /// #161：升級後基本欄位與銷售的舊欄位代號都是 website。匯出時舊欄位改用固定的別名（欄位權限跟著改），匯出檔匯得回去；
    /// 停用舊欄位後也一樣（匯出含停用欄位）。套件代碼 sales 是內建的，匯回時換一個代碼。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportAfterTheUpgrade_AliasesTheOldWebsite_AndImportsBack(bool deactivateOld)
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("sales", CrmMasterTests.SalesBody);
        WebsiteContributedBySales(rig);
        await UpgradeSalesAsync(rig);
        if (deactivateOld)
        {
            var off = await rig.Admin.PutAsJsonAsync($"{Base}/fields/{rig.FieldId("sales", "partner/partner.website")}/status", new { status = "inactive" });
            off.StatusCode.Should().Be(HttpStatusCode.OK, await off.Content.ReadAsStringAsync() + rig.LastError());
        }

        var (package, _) = await rig.ExportAsync("sales");
        var contribution = package.GetProperty("contributions").EnumerateArray().Single(c => c.GetProperty("master").GetString() == "partner");
        contribution.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("code").GetString())
            .Should().BeEquivalentTo(["creditLevel", "overDeliveryPercent", "salesTax", "salesCurrency", "website_2"]);
        contribution.GetProperty("fieldAccess").EnumerateArray().Select(a => a.GetProperty("field").GetString())
            .Should().BeEquivalentTo(["partner/partner.creditLevel", "partner/partner.website_2"]);
        (await rig.ExportAsync("sales")).Package.GetRawText().Should().Be(package.GetRawText(), "同一個資料庫匯出結果固定");

        await ImportAsCopyAndOpenAsync(package, target =>
        {
            target.Blocks(Partner)[1].Fields.Should().BeEquivalentTo(
                ["信用等級:Enum:Active", "超交容許 %:Percent:Active", "預設銷項稅別:Reference:Active", "預設銷售幣別:Reference:Active",
                    deactivateOld ? "網站:Url:Inactive" : "網站:Url:Active"]);
            var alias = target.FieldId("sales-copy", "partner/partner.website_2");
            target.Db(db => db.Set<FieldPermission>().Count(p => p.FieldId == alias && p.Access == FieldAccess.Hidden)).Should().Be(1);
        });
    }

    /// <summary>#161：往來對象先升到有基本「網站」、銷售還在舊版時，銷售的更新頁照原代號比對舊欄位，不把基本欄位算進貢獻。</summary>
    [Fact]
    public async Task PreviewWithBothWebsites_ComparesTheContributedOneUnderItsOwnCode()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("sales", CrmMasterTests.SalesBody);
        WebsiteContributedBySales(rig);
        await UpgradeSalesAsync(rig);
        // 銷售退回舊版：基準重新帶舊的貢獻欄位，欄位本來就還在
        rig.Db(db =>
        {
            var sales = db.Set<App>().Single(a => a.Key == "sales");
            RewriteVersion(db, sales, "1.2.0", p => p["contributions"]!.AsArray().Single(c => (string?)c!["master"] == "partner")!["fields"]!.AsArray()
                .Add(JsonNode.Parse("""{ "code": "website", "type": "url", "label": { "zh-TW": "網站", "en-US": "Website", "th": "เว็บไซต์", "vi": "Trang web" }, "config": {} }""")));
        });

        var preview = await PreviewAsync(rig, "sales");

        var website = preview.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).Where(id => id.Contains("website")).ToList();
        website.Should().Equal("field:partner/partner.website");
        Category(preview, "field:partner/partner.website").Should().Be("removedInNew");
    }

    /// <summary>#161：選項代號撞到主檔基本欄位的選項時（下拉欄位升成基本欄位的情形）同樣改用別名。</summary>
    [Fact]
    public async Task ExportAliasesAContributedOptionThatClashesWithABaseOption()
    {
        using var rig = new SharedMasterRig();
        await rig.OpenOkAsync("sales", CrmMasterTests.SalesBody);
        rig.Db(db =>
        {
            var sales = db.Set<App>().Single(a => a.Key == "sales");
            var option = db.Set<AppOption>().Single(o => o.AppId == sales.Id && o.Name == "partner/partner.a");
            db.Set<AppOption>().Remove(option);
            db.Set<AppOption>().Add(new AppOption { AppId = sales.Id, Name = "partner/partner.customer", OptionId = option.OptionId });
        });

        var (package, _) = await rig.ExportAsync("sales");
        var contribution = package.GetProperty("contributions").EnumerateArray().Single(c => c.GetProperty("master").GetString() == "partner");
        contribution.GetProperty("fields")[0].GetProperty("options").EnumerateArray().Select(o => o.GetProperty("code").GetString())
            .Should().Equal("customer_2", "b", "c");

        await ImportAsCopyAndOpenAsync(package, _ => { });
    }

    private static async Task ImportAsCopyAndOpenAsync(JsonElement package, Action<SharedMasterRig> verify)
    {
        var node = JsonNode.Parse(package.GetRawText())!;
        node["manifest"]!["id"] = "sales-copy";
        using var target = new SharedMasterRig();
        await target.ImportAsync(node.ToJsonString());
        // 匯出檔的群組代號是來源資料庫的群組代碼，開啟時照檔案裡的代號全部新建
        await target.OpenOkAsync("sales-copy", new
        {
            groupMap = node["groups"]!.AsArray().ToDictionary(g => (string)g!["code"]!, _ => (object)new { mode = "create" }),
            masters = new Dictionary<string, object>
            {
                ["partner"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } },
                ["contact"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } },
                ["item"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } }
            }
        });
        await target.AssertIntegrityAsync();
        verify(target);
    }

    private static void RewriteVersion(DynamicModules.Domain.Data.DynamicDbContext db, App app, string version, Action<JsonNode> edit)
    {
        app.PackageVersion = version;
        var baseline = db.Set<AppBaseline>().Single(b => b.AppId == app.Id);
        var node = JsonNode.Parse(baseline.PackageJson)!;
        node["manifest"]!["version"] = version;
        edit(node);
        baseline.PackageJson = node.ToJsonString();
    }

    /// <summary>
    /// 剛開啟的銷售改回舊版樣子：網站欄位搬進銷售區塊、改記在銷售名下，欄位權限照舊版（和信用等級同一組：只給貢獻者看、銷售查詢隱藏），
    /// 兩份基準與版號跟著改回。
    /// </summary>
    private static void WebsiteContributedBySales(SharedMasterRig rig) => rig.Db(db =>
    {
        var partner = db.Set<App>().Single(a => a.Key == "partner");
        var sales = db.Set<App>().Single(a => a.Key == "sales");
        var binding = db.Set<AppField>().Single(f => f.AppId == partner.Id && f.Name == "partner.website");
        var fieldId = binding.FieldId;
        var creditId = db.Set<AppField>().Single(f => f.AppId == sales.Id && f.Name == "partner/partner.creditLevel").FieldId;
        db.Set<AppField>().Remove(binding);
        db.Set<AppField>().Add(new AppField { AppId = sales.Id, Name = "partner/partner.website", FieldId = fieldId });
        var field = db.Set<Field>().Single(f => f.Id == fieldId);
        var credit = db.Set<Field>().Single(f => f.Id == creditId);
        field.BlockId = credit.BlockId;
        field.VisibilityRestricted = credit.VisibilityRestricted;
        foreach (var p in db.Set<FieldPermission>().Where(p => p.FieldId == creditId).ToList())
            db.Set<FieldPermission>().Add(new FieldPermission { FieldId = fieldId, GroupId = p.GroupId, Access = p.Access });
        foreach (var g in db.Set<FieldGrant>().Where(g => g.FieldId == creditId).ToList())
            db.Set<FieldGrant>().Add(new FieldGrant { FieldId = fieldId, GroupId = g.GroupId, AppId = g.AppId, SourceKind = g.SourceKind });

        JsonNode? website = null;
        RewriteVersion(db, partner, "1.0.1", p =>
        {
            var fields = p["modules"]![0]!["blocks"]![0]!["fields"]!.AsArray();
            website = fields.Single(f => (string?)f!["code"] == "website");
            fields.Remove(website);
        });
        RewriteVersion(db, sales, "1.2.0", p =>
        {
            var contribution = p["contributions"]!.AsArray().Single(c => (string?)c!["master"] == "partner")!;
            contribution["fields"]!.AsArray().Add(website!.DeepClone());
            contribution["fieldAccess"]!.AsArray().Add(new JsonObject
            {
                ["field"] = "partner/partner.website", ["group"] = "viewer", ["access"] = "hidden"
            });
        });
    });

    /// <summary>主檔的版號、匯入副本的版號都改小，內建目錄版就是新版（同 BuiltInMasterRoundTripTests 的做法）。</summary>
    private static void MakeMasterOlder(SharedMasterRig rig) => rig.Db(db =>
    {
        db.Set<App>().Single(a => a.Key == "partner").PackageVersion = Older;
        if (db.Set<AppPackage>().SingleOrDefault(p => p.Key == "partner") is { } row)
        {
            var json = JsonNode.Parse(row.Json)!;
            json["manifest"]!["version"] = Older;
            row.Json = json.ToJsonString();
            row.Version = Older;
        }
    });
}
