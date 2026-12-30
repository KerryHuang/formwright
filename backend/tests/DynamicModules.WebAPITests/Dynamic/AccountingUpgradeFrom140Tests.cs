using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 會計 1.4.0（格式 35）升到 1.5.0（fl1，格式 39；fl1 設計 §7、T-AN13）。舊版由目前的內建檔倒推：拿掉 certReturned 的入帳後可補、
/// 折讓的 certPending 公式恢復啟用、營業稅明細帳拿掉 sallow 參照、開立事件的 certPending 改回讀折讓的公式、401 未收回列拿掉經參照的條件。
/// 舊版目錄的主機開啟並建資料，再接同一個資料庫、用目前的內建目錄升級（同「重新啟動」）。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class AccountingUpgradeFrom140Tests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly string _oldDir = Path.Combine(Path.GetTempPath(), $"dm-acc140-{Guid.NewGuid():N}");
    private readonly TestApp _old;
    private TestApp? _new;

    public AccountingUpgradeFrom140Tests()
    {
        Directory.CreateDirectory(_oldDir);
        foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json"))
            File.Copy(file, Path.Combine(_oldDir, Path.GetFileName(file)));
        // 會計舊版從 1.5.0 夾具（格式 39）倒回去，現行套件之後新增的鍵不用逐版剝除
        File.Copy(Path.Combine(AppContext.BaseDirectory, "apps-prev", "accounting-1.5.0.json"), Path.Combine(_oldDir, "accounting.app.json"), true);
        Rewrite("accounting.app.json", Accounting140);
        var catalog = AppCatalog.Load(_oldDir);
        _old = new TestApp { ExtraServices = s => { s.RemoveAll<AppCatalog>(); s.AddSingleton(catalog); } };
        _old.Clock.Fixed = new DateTime(2026, 12, 16, 10, 0, 0);
    }

    public void Dispose()
    {
        _new?.Dispose();
        _old.Dispose();
        Directory.Delete(_oldDir, true);
    }

    private void Rewrite(string file, Action<JsonNode> change)
    {
        var path = Path.Combine(_oldDir, file);
        var node = JsonNode.Parse(File.ReadAllText(path))!;
        change(node);
        File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static JsonObject Module(JsonNode p, string code) => p["modules"]!.AsArray().OfType<JsonObject>().Single(m => (string?)m["code"] == code);

    private static JsonArray FieldsOf(JsonObject module) => module["blocks"]!.AsArray().OfType<JsonObject>().Select(b => b["fields"]!.AsArray()).First(f => f.Any());

    private static JsonObject Field(JsonObject module, string code) =>
        module["blocks"]!.AsArray().OfType<JsonObject>().SelectMany(b => b["fields"]!.AsArray().OfType<JsonObject>()).Single(f => (string?)f["code"] == code);

    /// <summary>fl1 對會計套件的改動倒回去（設計 §6.1～§6.4）。</summary>
    private static void Accounting140(JsonNode p)
    {
        p["formatVersion"] = 35;
        p["manifest"]!["version"] = "1.4.0";
        var sallow = Module(p, "sallow");
        Field(sallow, "certReturned")["config"]!.AsObject().Remove("editableAfterBooking").Should().BeTrue();
        Field(sallow, "certPending").Remove("active").Should().BeTrue();
        var vat = Module(p, "vat");
        Field(vat, "certPending")["label"] = new JsonObject
        {
            ["zh-TW"] = "未收回折讓證明單", ["en-US"] = "Allowance certificates not returned",
            ["th"] = "หนังสือลดหนี้ที่ยังไม่ได้คืน", ["vi"] = "Chứng từ giảm giá chưa thu hồi",
        };
        foreach (var block in vat["blocks"]!.AsArray().OfType<JsonObject>())
        {
            var fields = block["fields"]!.AsArray();
            foreach (var f in fields.Where(f => (string?)f!["code"] == "sallow").ToList()) fields.Remove(f);
        }
        var issue = p["events"]!.AsArray().OfType<JsonObject>().Single(e => (string?)e["code"] == "acc-sallow-issue");
        var set = issue["effects"]!.AsArray().OfType<JsonObject>().Single(e => (string?)e["code"] == "vat")["set"]!.AsArray();
        set.Remove(set.OfType<JsonObject>().Single(s => (string?)s["to"] == "vat.sallow"));
        var pending = set.OfType<JsonObject>().Single(s => (string?)s["to"] == "vat.certPending");
        pending.Remove("formula");
        pending["from"] = new JsonObject { ["side"] = "header", ["field"] = "sallow.certPending" };
        var line = p["reports"]!.AsArray().OfType<JsonObject>().SelectMany(r => r["definition"]?["layout"]?["lines"]?.AsArray().OfType<JsonObject>() ?? [])
            .Single(l => (string?)l["id"] == "certPending");
        var filters = line["filters"]!.AsArray();
        filters.Remove(filters.OfType<JsonObject>().Single(f => (string?)f["field"]!["via"] == "vat.sallow"));
    }

    private HttpClient NewAdmin()
    {
        if (_new is null)
        {
            _new = new TestApp(seedDemoPeople: false, sharedConnectionString: _old.ConnectionString);
            _new.Clock.Fixed = _old.Clock.Fixed;
        }
        return _new.AsUser();
    }

    private T Db<T>(TestApp app, Func<DynamicDbContext, T> body)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var result = body(db);
        db.SaveForTests();
        return result;
    }

    private string VersionOf(TestApp app, string key) => Db(app, db => db.Set<App>().Single(a => a.Key == key).PackageVersion);

    private static decimal? Value(JsonElement report, string id) =>
        report.GetProperty("statement").GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("id").GetString() == id)
            .GetProperty("values").EnumerateArray().First() is { ValueKind: JsonValueKind.Number } v ? v.GetDecimal() : null;

    private static async Task<HttpResponseMessage> SetAsync(AccountingRig acc, HttpClient c, long id, Dictionary<string, object> values) =>
        await c.PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = (await acc.GetAsync(id)).GetProperty("rowVersion").GetString() });

    /// <summary>開一張銷項發票（開立），再開一張價格折讓 100（returned＝開立前勾證明單已收回）並開立；回傳折讓 Id。</summary>
    private static async Task<long> AllowanceAsync(AccountingRig acc, TestApp app, long customer, string invoiceNo, bool returned)
    {
        var admin = app.AsUser();
        var h = await acc.F("sinv");
        var l = await acc.F("sinv-line");
        var created = await admin.PostAsJsonAsync($"{Base}/modules/{acc.Key("sinv")}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = customer },
            details = new Dictionary<string, object[]>
            {
                [acc.Key("sinv-line")] = [new { values = new Dictionary<string, object> { [l["品名"]] = "顧問費", [l["數量"]] = 1, [l["單價"]] = 10000 } }]
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var sinv = Id(await JsonOf(created));
        var issued = await SetAsync(acc, app.AsUser(Clerk), sinv, new() { [h["狀態"]] = await acc.Opt("sinv", "狀態", "已開立"), [h["發票號碼"]] = invoiceNo });
        issued.StatusCode.Should().Be(HttpStatusCode.OK, await issued.Content.ReadAsStringAsync());
        var line = (await acc.GetAsync(sinv)).GetProperty("details").GetProperty(acc.Key("sinv-line")).EnumerateArray().Single();

        var a = await acc.F("sallow");
        var al = await acc.F("sallow-line");
        var values = new Dictionary<string, object> { [a["銷項發票"]] = sinv };
        if (returned) values[a["證明單已收回"]] = true;
        var draft = await admin.PostAsJsonAsync($"{Base}/modules/{acc.Key("sallow")}/records", new
        {
            values,
            details = new Dictionary<string, object[]>
            {
                [acc.Key("sallow-line")] = [new { values = new Dictionary<string, object>
                {
                    [al["發票明細"]] = Id(line), [al["折讓類別"]] = await acc.Opt("sallow-line", "折讓類別", "價格折讓"), [al["退貨數量"]] = 0, [al["價格折讓金額"]] = 100
                } }]
            }
        });
        draft.StatusCode.Should().Be(HttpStatusCode.Created, await draft.Content.ReadAsStringAsync());
        var id = Id(await JsonOf(draft));
        var done = await SetAsync(acc, app.AsUser(Clerk), id, new() { [a["狀態"]] = await acc.Opt("sallow", "狀態", "已開立") });
        done.StatusCode.Should().Be(HttpStatusCode.OK, await done.Content.ReadAsStringAsync());
        return id;
    }

    /// <summary>
    /// T-AN13：升版前開立的兩張折讓（一張勾收回、一張沒勾）升版後 401 照舊快照為 1；沒勾那張開立後可以補勾（欄位設定已生效），
    /// 但它沒有 sallow 參照，401 仍為 1（已知限制，設計 §16）。升版後新開的折讓走新做法：補勾後不再算。
    /// 另驗升版項目（§7）：certReturned 的入帳後可補、vat.sallow、事件映射、停用 sallow.certPending、401 的條件都套用。
    /// </summary>
    [Fact]
    public async Task T_AN13_From140_OldRowsKeepTheirSnapshot_NewSettingsApply()
    {
        var oldAdmin = _old.AsUser();
        var acc = await AccountingRig.OpenAsync(oldAdmin);
        VersionOf(_old, "accounting").Should().Be("1.4.0");
        var customer = await PartnerAsync(oldAdmin, "晨曦機械");
        await AllowanceAsync(acc, _old, customer, "AB00000001", returned: true);
        var open = await AllowanceAsync(acc, _old, customer, "AB00000002", returned: false);
        Value(await acc.RunAsync("營業稅申報彙總（401 對照）"), "certPending").Should().Be(1);
        (await SetAsync(acc, _old.AsUser(Clerk), open, new() { [(await acc.F("sallow"))["證明單已收回"]] = true }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "舊版開立後鎖住");

        var admin = NewAdmin();
        var res = await admin.PostAsJsonAsync($"{Apps}/accounting/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var preview = await JsonOf(res);
        var items = preview.GetProperty("items").EnumerateArray().ToList();
        var ids = items.Select(i => i.GetProperty("id").GetString()).ToList();
        ids.Should().Contain(["field:sallow.certReturned", "field:vat.sallow", "field:sallow.certPending", "field:vat.certPending"], string.Join(", ", ids));
        JsonElement Item(string id) => items.Single(i => i.GetProperty("id").GetString() == id);
        foreach (var id in new[] { "field:sallow.certReturned", "field:vat.sallow", "field:sallow.certPending", "field:vat.certPending" })
            Item(id).GetProperty("applicable").GetBoolean().Should().BeTrue(id);
        var chosen = items.Where(i => i.GetProperty("applicable").GetBoolean() && i.GetProperty("defaultSelected").GetBoolean())
            .Select(i => i.GetProperty("id").GetString()).ToArray();
        var applied = await admin.PostAsJsonAsync($"{Apps}/accounting/upgrade", new { token = preview.GetProperty("token").GetString(), items = chosen });
        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
        VersionOf(_new!, "accounting").Should().Be("1.6.0");

        var now = await AccountingRig.AttachAsync(admin);
        var returnedKey = (await now.F("sallow"))["證明單已收回"];
        Db(_new!, db => db.Set<Field>().Single(f => f.Key == returnedKey).Config.EditableAfterBooking).Should().BeTrue();
        var pendingKey = (await now.F("sallow"))["證明單未收回（筆）"];
        Db(_new!, db => db.Set<Field>().Single(f => f.Key == pendingKey).Status).Should().Be(FieldStatus.Inactive, "公式停用");
        (await now.F("vat")).Should().ContainKey("銷貨折讓");
        var report = Db(_new!, db => db.Set<Report>().Single(r => r.Id == db.Set<AppReport>().Single(x => x.Code == "acc401").ReportId).DefinitionJson);
        report.Should().Contain("\"op\":\"ne\",\"value\":true", "401 未收回列套用經參照的條件");

        Value(await now.RunAsync("營業稅申報彙總（401 對照）"), "certPending").Should().Be(1, "升版前的列照舊快照");
        var tick = await SetAsync(now, _new!.AsUser(Clerk), open, new() { [(await now.F("sallow"))["證明單已收回"]] = true });
        tick.StatusCode.Should().Be(HttpStatusCode.OK, await tick.Content.ReadAsStringAsync());
        Value(await now.RunAsync("營業稅申報彙總（401 對照）"), "certPending").Should().Be(1, "舊列沒有 sallow 參照（已知限制）");

        var fresh = await AllowanceAsync(now, _new!, customer, "AB00000003", returned: false);
        Value(await now.RunAsync("營業稅申報彙總（401 對照）"), "certPending").Should().Be(2);
        (await SetAsync(now, _new!.AsUser(Clerk), fresh, new() { [(await now.F("sallow"))["證明單已收回"]] = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        Value(await now.RunAsync("營業稅申報彙總（401 對照）"), "certPending").Should().Be(1, "升版後開立的走新做法");
    }

    /// <summary>
    /// 審查 P1-05、P1-06：開立事件改了 certPending 的寫法、401 改了讀法，兩者在預覽互為相依（只套一邊回 400）；
    /// 只套「停用 sallow.certPending」而保留仍讀它的舊事件，套完檢查回 400，整筆不套。
    /// </summary>
    [Fact]
    public async Task P1_05_06_PartialSelections_AreRejected_EventAndReportGoTogether()
    {
        var oldAdmin = _old.AsUser();
        await AccountingRig.OpenAsync(oldAdmin);
        var admin = NewAdmin();
        async Task<JsonElement> PreviewAsync()
        {
            var res = await admin.PostAsJsonAsync($"{Apps}/accounting/upgrade/preview", new { });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            return await JsonOf(res);
        }
        var preview = await PreviewAsync();
        var items = preview.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetString()!);
        List<string> Deps(string id) => items[id].GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()!).ToList();
        Deps("event:acc-sallow-issue").Should().Contain("report:acc401");
        Deps("report:acc401").Should().Contain("event:acc-sallow-issue");

        async Task<HttpResponseMessage> ApplyAsync(JsonElement p, params string[] chosen) =>
            await admin.PostAsJsonAsync($"{Apps}/accounting/upgrade", new { token = p.GetProperty("token").GetString(), items = chosen });
        var eventOnly = await ApplyAsync(preview, "event:acc-sallow-issue", "field:vat.sallow");
        eventOnly.StatusCode.Should().Be(HttpStatusCode.BadRequest, await eventOnly.Content.ReadAsStringAsync());
        (await eventOnly.Content.ReadAsStringAsync()).Should().Contain("report:acc401");

        var retireOnly = await ApplyAsync(await PreviewAsync(), "field:sallow.certPending");
        retireOnly.StatusCode.Should().Be(HttpStatusCode.BadRequest, await retireOnly.Content.ReadAsStringAsync());
        (await retireOnly.Content.ReadAsStringAsync()).Should().Contain("仍讀取或寫入它");
        VersionOf(_new!, "accounting").Should().Be("1.4.0", "整筆不套");
        var pendingKey = (await (await AccountingRig.AttachAsync(admin)).F("sallow"))["證明單未收回（筆）"];
        Db(_new!, db => db.Set<Field>().Single(f => f.Key == pendingKey).Status).Should().Be(FieldStatus.Active, "回滾，舊公式照舊啟用");
    }
}
