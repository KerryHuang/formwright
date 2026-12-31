using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesConversion;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 整合轉換（pb1 設計 D-03、D-14、D-15、D-16、TD-02、TD-06；驗收 PB1-21～PB1-27；Review Focus 5）：
/// 擁有者 test-owner 的整合 fromPartner（設計寫 t-from-partner，整合代號不收連字號） 宣告轉換 t-p-to-doc（夥伴 test-partner 的 p-doc → 擁有者的 t-doc），
/// 夥伴開著才能轉、關閉時轉換消失但追溯保留、重開後延續；整合不是 Active 時轉換當不存在，不信任儲存的旗標。
/// </summary>
public partial class IntegrationConversionTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string NotFound = "轉換定義不存在或已停用";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;
    private readonly HttpClient _sales;
    private readonly HttpClient _keeper;

    public IntegrationConversionTests()
    {
        _admin = _app.AsUser();
        _sales = _app.AsUser("sales01");
        _keeper = _app.AsUser(ConversionQuantityRig.KeeperUser);
    }

    public void Dispose() => _app.Dispose();

    // ---- 套件 ----

    private Task<HttpResponseMessage> ImportAsync(string json) =>
        _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    private async Task<string> RejectedAsync(string json)
    {
        var res = await ImportAsync(json);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return body;
    }

    private async Task ImportOkAsync(string json)
    {
        var res = await ImportAsync(json);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private async Task OpenAsync(string id)
    {
        var res = await _admin.PostAsJsonAsync($"{Apps}/packages/{id}/open", new { groupMap = new Dictionary<string, object>() });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private async Task CloseAsync(string app) =>
        (await _admin.PostAsJsonAsync($"{Apps}/{app}/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);

    private async Task ReopenAsync(string app)
    {
        var res = await _admin.PostAsync($"{Apps}/{app}/reopen", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>管理員啟用整合（整合預設停用），會觸發調和。</summary>
    private async Task EnableAsync()
    {
        var res = await _admin.PutAsJsonAsync($"{Apps}/{P.Owner}/integrations/{P.Integration}", new { enabled = true });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private T Db<T>(Func<DynamicDbContext, T> body)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var result = body(db);
        db.SaveForTests();
        return result;
    }

    private AppIntegration Row() => Db(db => db.Set<AppIntegration>().AsNoTracking().Single(x => x.Code == P.Integration));

    private Conversion StoredConversion() => Db(db => db.Set<Conversion>().AsNoTracking().Single(c => c.Key == P.Conversion));

    /// <summary>除了 mis 與 <paramref name="except"/>，每個群組對模組都有全部動作（已有授權的群組不重複加）。</summary>
    private void Grant(string moduleKey, string? except = null) => Db(db =>
    {
        var code = db.Set<Module>().Single(m => m.Key == moduleKey).ProgramCode;
        var granted = db.Set<GroupProgramPrivilege>().Where(x => x.ProgramCode == code).Select(x => x.GroupId).ToHashSet();
        foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis" && g.Key != except).ToList().Where(g => !granted.Contains(g.Id)))
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
            {
                GroupId = group.Id, ProgramCode = code, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true, CanPrint = true, CanAmt = true
            });
        return 0;
    });

    /// <summary>開啟夥伴與擁有者（整合 Active），給業務群組兩邊權限；倉管看不到來源（PB1-25）。</summary>
    private async Task SetupAsync(string? owner = null, string? partner = null)
    {
        await ImportOkAsync(partner ?? P.PartnerPackage());
        await ImportOkAsync(owner ?? P.OwnerPackage());
        await OpenAsync(P.Partner);
        await OpenAsync(P.Owner);
        await EnableAsync();
        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Active, row.Reason);
        foreach (var m in new[] { P.PDoc, P.PDocLine }) Grant(m, except: ConversionQuantityRig.WarehouseGroup);
        foreach (var m in new[] { P.TDoc, P.TDocLine }) Grant(m);
    }

    private sealed record Source(long Id, long LineId);

    /// <summary>來源 P-001（狀態 open），第 1 列數量 6。</summary>
    private async Task<Source> NewSourceAsync(string no = "P-001", decimal qty = 6)
    {
        var head = await FieldsByLabel(_admin, P.PDoc);
        var line = await FieldsByLabel(_admin, P.PDocLine);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{P.PDoc}/records", new
        {
            values = new Dictionary<string, object> { [head["no"]] = no, [head["memo"]] = "夥伴備註" },
            details = new Dictionary<string, object[]> { [P.PDocLine] = [new { values = new Dictionary<string, object> { [line["item"]] = "六角螺絲", [line["qty"]] = qty } }] }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        return new Source(body.GetProperty("id").GetInt64(), body.GetProperty("details").GetProperty(P.PDocLine)[0].GetProperty("id").GetInt64());
    }

    private async Task<JsonElement?> AvailableAsync(HttpClient client, Source s)
    {
        var res = await client.GetAsync($"{Base}/records/{s.Id}/conversions");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).EnumerateArray().Where(c => c.GetProperty("key").GetString() == P.Conversion).Cast<JsonElement?>().FirstOrDefault();
    }

    private static decimal Remaining(JsonElement conversion) => conversion.GetProperty("lines")[0].GetProperty("remaining").GetDecimal();

    private Task<HttpResponseMessage> ConvertAsync(HttpClient client, Source s, decimal qty) =>
        client.PostAsJsonAsync($"{Base}/records/{s.Id}/conversions/{P.Conversion}/convert",
            new { lines = new[] { new { sourceLineId = s.LineId, quantity = qty } } });

    private async Task<long> ConvertOkAsync(Source s, decimal qty)
    {
        var res = await ConvertAsync(_sales, s, qty);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<JsonElement> GetAsync(long id) => await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"));

    private int TargetCount() => Db(db =>
    {
        var id = db.Set<Module>().Single(m => m.Key == P.TDoc).Id;
        return db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count(r => r.ModuleId == id && !r.DeleteFlag);
    });

    private async Task NotFoundAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, body);
    }

    // ---- PB1-21～PB1-25 ----

    [Fact]
    public async Task IntegrationConversion_PartnerOpen_Converts()
    {
        // PB1-21
        await SetupAsync();
        var s = await NewSourceAsync();
        var before = await AvailableAsync(_sales, s);
        before.Should().NotBeNull();
        before!.Value.GetProperty("allowed").GetBoolean().Should().BeTrue(before.Value.GetRawText());
        Remaining(before.Value).Should().Be(6);

        var target = await ConvertOkAsync(s, 4);
        var record = await GetAsync(target);
        var head = await FieldsByLabel(_admin, P.TDoc);
        var line = await FieldsByLabel(_admin, P.TDocLine);
        record.GetProperty("values").GetProperty(head["fromP"]).GetInt64().Should().Be(s.Id);
        record.GetProperty("values").GetProperty(head["memo"]).GetString().Should().Be("夥伴備註");
        var row = record.GetProperty("details").GetProperty(P.TDocLine)[0];
        row.GetProperty("values").GetProperty(line["fromLine"]).GetInt64().Should().Be(s.LineId);
        row.GetProperty("references").GetProperty(line["fromLine"]).GetProperty("title").GetString().Should().Be($"P-001 #{s.LineId} · 六角螺絲");
        Remaining((await AvailableAsync(_sales, s))!.Value).Should().Be(2);
    }

    [Fact]
    public async Task IntegrationConversion_PartnerClosed_HiddenAndTraceKept()
    {
        // PB1-22
        await SetupAsync();
        var s = await NewSourceAsync();
        var target = await ConvertOkAsync(s, 4);
        await CloseAsync(P.Partner);

        Row().Status.Should().Be(IntegrationStatus.Suspended);
        var record = await GetAsync(target);
        var head = await FieldsByLabel(_admin, P.TDoc);
        var line = await FieldsByLabel(_admin, P.TDocLine);
        record.GetProperty("values").GetProperty(head["fromP"]).GetInt64().Should().Be(s.Id);
        record.GetProperty("details").GetProperty(P.TDocLine)[0].GetProperty("values").GetProperty(line["fromLine"]).GetInt64().Should().Be(s.LineId);
        await NotFoundAsync(await ConvertAsync(_admin, s, 1));
        StoredConversion().Active.Should().BeFalse();
    }

    [Fact]
    public async Task IntegrationConversion_PartnerReopened_Resumes()
    {
        // PB1-23
        await SetupAsync();
        var s = await NewSourceAsync();
        await ConvertOkAsync(s, 4);
        await CloseAsync(P.Partner);
        await ReopenAsync(P.Partner);

        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Active, row.Reason);
        var available = (await AvailableAsync(_sales, s))!.Value;
        available.GetProperty("lines")[0].GetProperty("converted").GetDecimal().Should().Be(4);
        Remaining(available).Should().Be(2);
        StoredConversion().Active.Should().BeTrue();
    }

    [Fact]
    public async Task IntegrationConversion_SuspendedTargetEditStillChecked()
    {
        // PB1-24：整合暫停時，目標改量照樣受來源剩餘量約束（D-06 不看開關）
        await SetupAsync();
        var s = await NewSourceAsync();
        var target = await ConvertOkAsync(s, 4);
        await CloseAsync(P.Partner);

        var record = await GetAsync(target);
        var row = record.GetProperty("details").GetProperty(P.TDocLine)[0];
        var line = await FieldsByLabel(_admin, P.TDocLine);
        var res = await _sales.PutAsJsonAsync($"{Base}/records/{target}", new
        {
            values = new { }, rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [P.TDocLine] = [new
                {
                    id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                    values = new Dictionary<string, object> { [line["qty"]] = 7 }
                }]
            }
        });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        JsonDocument.Parse(body).RootElement.GetProperty("message").GetString().Should().StartWith("超過來源明細的數量");
    }

    [Fact]
    public async Task IntegrationConversion_NoSourceRead_404()
    {
        // PB1-25：倉管對目標有新增權、對來源沒有讀取權：整合不代授權限
        await SetupAsync();
        var s = await NewSourceAsync();
        var before = TargetCount();
        await NotFoundAsync(await ConvertAsync(_keeper, s, 1));
        TargetCount().Should().Be(before);
    }

    [Fact]
    public async Task IntegrationConversion_PartnerClosedBeforeReconcile_NotFound()
    {
        // Review Focus 5（TD-02 陷阱）：夥伴剛關閉、調和還沒跑，Conversion.Active 仍是 true，轉換也必須已經不能用
        await SetupAsync();
        var s = await NewSourceAsync();
        Db(db =>
        {
            db.Set<App>().Single(a => a.Key == P.Partner).Status = AppStatus.Closed;
            return 0;
        });
        StoredConversion().Active.Should().BeTrue();
        Row().Status.Should().Be(IntegrationStatus.Active);

        await NotFoundAsync(await ConvertAsync(_sales, s, 1));
        await NotFoundAsync(await _sales.GetAsync($"{Base}/records/{s.Id}/conversions/{P.Conversion}/inputs"));
        (await AvailableAsync(_sales, s)).Should().BeNull();
    }

    [Fact]
    public async Task IntegrationConversion_IntegrationDisabledBeforeReconcile_NotFound()
    {
        // TD-02：整合被停用的旗標先寫進去、調和還沒跑：同樣當不存在（推導狀態是 Disabled）
        await SetupAsync();
        var s = await NewSourceAsync();
        Db(db =>
        {
            db.Set<AppIntegration>().Single(x => x.Code == P.Integration).Enabled = false;
            return 0;
        });
        await NotFoundAsync(await ConvertAsync(_sales, s, 1));
        (await AvailableAsync(_sales, s)).Should().BeNull();
    }

    // ---- 生命週期：客戶停用、設計器改定義 ----

    [Fact]
    public async Task IntegrationConversion_CustomerDisabled_NotReenabledOnResume()
    {
        // D-14：客戶在設計器自己停用的整合轉換，恢復時不被打開（同事件的 suspendedActive）
        await SetupAsync();
        Db(db =>
        {
            db.Set<Conversion>().Single(c => c.Key == P.Conversion).Active = false;
            return 0;
        });
        await CloseAsync(P.Partner);
        IntegrationItems.TryParse(Row().ItemsJson)!.SuspendedActive!.Conversions.Should().NotContain(P.Conversion);
        await ReopenAsync(P.Partner);

        StoredConversion().Active.Should().BeFalse();
        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Active, row.Reason);
    }

    [Fact]
    public async Task IntegrationConversion_CustomerRenamed_KeptOnResume()
    {
        // 審查 T6 建議 6：夥伴關閉再開，恢復啟用時不把客戶改過的名稱蓋回宣告值（名稱不算定義衝突）
        await SetupAsync();
        var renamed = new I18nText(new Dictionary<string, string> { ["zh-TW"] = "客戶自訂的轉換名稱" });
        Db(db => db.Set<Conversion>().Single(x => x.Key == P.Conversion).NameI18n = renamed);
        await CloseAsync(P.Partner);
        await ReopenAsync(P.Partner);

        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Active, row.Reason);
        var stored = StoredConversion();
        stored.Active.Should().BeTrue();
        stored.NameI18n.Resolve("zh-TW").Should().Be("客戶自訂的轉換名稱");
    }

    [Fact]
    public async Task IntegrationConversion_DesignerEdited_Blocked()
    {
        // D-14：設計器改了整合轉換的定義，下次調和判為 itemConflict、整合 Blocked
        await SetupAsync();
        Db(db =>
        {
            var c = db.Set<Conversion>().Single(x => x.Key == P.Conversion);
            c.Definition = c.Definition with { Header = c.Definition.Header with { Copy = [] } };
            return 0;
        });
        await CloseAsync(P.Partner);
        await ReopenAsync(P.Partner);

        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Blocked);
        row.Reason.Should().StartWith("itemConflict").And.Contain(P.Conversion);
        StoredConversion().Active.Should().BeFalse();

        // 閘門（TD-02）看推導不只看旗標：Blocked 時就算旗標被打開，三個入口仍當轉換不存在（審查 T6 建議 2）
        await GateClosedEvenIfFlagOnAsync();
    }

    /// <summary>直接把整合轉換的旗標打開（模擬漏關或之後新增的入口），確認閘門仍擋：轉換 404、可轉清單不列、轉換輸入 404。</summary>
    private async Task GateClosedEvenIfFlagOnAsync()
    {
        Db(db => db.Set<Conversion>().Single(x => x.Key == P.Conversion).Active = true);
        var s = Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking()
            .Where(r => r.ModuleId == db.Set<Module>().Single(m => m.Key == P.PDoc).Id && !r.DeleteFlag).Select(r => r.Id).ToList());
        var source = s.Count > 0 ? new Source(s[0], 0) : await NewSourceAsync();
        await NotFoundAsync(await ConvertAsync(_admin, source, 1));
        (await AvailableAsync(_admin, source)).Should().BeNull();
        await NotFoundAsync(await _admin.GetAsync($"{Base}/records/{source.Id}/conversions/{P.Conversion}/inputs"));
    }

    [Fact]
    public async Task IntegrationConversion_PartnerClosedHeld_FlagOffAndResumes()
    {
        // 審查 T6 建議 1（D-14、計畫 Step 3）：onPartnerClosed: block 的夥伴關閉 → 整合 Held；轉換旗標也關（不只靠閘門），恢復照 suspendedActive 打開
        await SetupAsync(P.OwnerPackage(onPartnerClosed: "block"));
        var s = await NewSourceAsync();
        await ConvertOkAsync(s, 4);
        await CloseAsync(P.Partner);

        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Held, row.Reason);
        StoredConversion().Active.Should().BeFalse();
        IntegrationItems.TryParse(row.ItemsJson)!.SuspendedActive!.Conversions.Should().Equal(P.Conversion);
        await NotFoundAsync(await ConvertAsync(_admin, s, 1));

        await ReopenAsync(P.Partner);
        row = Row();
        row.Status.Should().Be(IntegrationStatus.Active, row.Reason);
        StoredConversion().Active.Should().BeTrue();
        Remaining((await AvailableAsync(_sales, s))!.Value).Should().Be(2);

        // Held 期間旗標被打開也一樣擋（閘門）
        await CloseAsync(P.Partner);
        Row().Status.Should().Be(IntegrationStatus.Held);
        await GateClosedEvenIfFlagOnAsync();
    }

    [Fact]
    public async Task IntegrationConversion_SourceStatesUnknownOption_Blocked()
    {
        // D-15：sourceStates 是夥伴狀態欄位的選項代號；上傳時夥伴的選項不一定已知，開啟時解析不到 → 整合 Blocked（unbound）
        await ImportOkAsync(P.PartnerPackage());
        await ImportOkAsync(P.OwnerPackage(conversions: $"[ {P.ConversionJson(sourceStates: "[\"approved\"]")} ]"));
        await OpenAsync(P.Partner);
        await OpenAsync(P.Owner);
        await EnableAsync();
        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Blocked);
        row.Reason.Should().StartWith("unbound").And.Contain(P.Conversion);
        Db(db => db.Set<Conversion>().Any(c => c.Key == P.Conversion)).Should().BeFalse();
    }

    // ---- 匯出 ----

    [Fact]
    public async Task IntegrationConversion_Export_InIntegrationOnly()
    {
        // TD-06：整合建立的轉換不進一般 conversions[]，以整合宣告匯出
        await SetupAsync();
        var res = await _admin.GetAsync($"{Apps}/{P.Owner}/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var package = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
        (package["conversions"]?.AsArray() ?? []).Select(c => (string?)c!["code"]).Should().NotContain(P.Conversion);
        var integration = package["integrations"]!.AsArray().Single(i => (string?)i!["code"] == P.Integration)!;
        integration["conversions"]!.AsArray().Select(c => (string?)c!["code"]).Should().Equal(P.Conversion);
        // 匯出的套件可以再匯入（升版號），升級預覽不把整合判成衝突
        package["manifest"]!["version"] = "1.0.1";
        var imported = await ImportAsync(package.ToJsonString());
        imported.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Created], await imported.Content.ReadAsStringAsync());
        var preview = await _admin.PostAsJsonAsync($"{Apps}/{P.Owner}/upgrade/preview", new { });
        var body = await preview.Content.ReadAsStringAsync();
        preview.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain("itemConflict");
    }

    // ---- 升級（TD-06） ----

    private const string IntegrationItemId = $"integration:{P.Integration}";

    /// <summary>匯入新版擁有者套件並預覽，回傳整合項目與預覽 token。</summary>
    private async Task<(JsonElement Item, string Token)> PreviewOwnerAsync(string json)
    {
        var imported = await ImportAsync(json);
        imported.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Created], await imported.Content.ReadAsStringAsync());
        var previewRes = await _admin.PostAsJsonAsync($"{Apps}/{P.Owner}/upgrade/preview", new { });
        previewRes.StatusCode.Should().Be(HttpStatusCode.OK, await previewRes.Content.ReadAsStringAsync());
        var preview = await JsonOf(previewRes);
        var item = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == IntegrationItemId);
        return (item, preview.GetProperty("token").GetString()!);
    }

    private Task<HttpResponseMessage> ApplyIntegrationAsync(string token) =>
        _admin.PostAsJsonAsync($"{Apps}/{P.Owner}/upgrade", new { token, items = new[] { IntegrationItemId } });

    /// <summary>匯入新版擁有者套件、預覽並套用整合項目；回傳預覽裡的整合項目。</summary>
    private async Task<JsonElement> UpgradeOwnerAsync(string json)
    {
        var (item, token) = await PreviewOwnerAsync(json);
        item.GetProperty("applicable").GetBoolean().Should().BeTrue(item.ToString());
        var res = await ApplyIntegrationAsync(token);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return item;
    }

    /// <summary>預覽項目的影響說明（code → detail）。</summary>
    private static Dictionary<string, string?> Impacts(JsonElement item) =>
        item.TryGetProperty("impacts", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().ToDictionary(i => i.GetProperty("code").GetString()!,
                i => i.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null)
            : [];

    [Fact]
    public async Task IntegrationConversion_Upgrade_UpdatesAndRetires()
    {
        // 新版宣告改了 t-p-to-doc（表頭不再複製備註）並新增 t-p-to-doc2：已登記的改成新定義、新的建立並登記；整合仍 Active
        await SetupAsync();
        var changed = P.ConversionJson().Replace("""[ { "from": "test-partner/p-doc.memo", "to": "t-doc.memo" } ]""", "[]");
        changed.Should().NotContain("p-doc.memo");
        await UpgradeOwnerAsync(P.OwnerPackage(version: "1.1.0", conversions: $"[ {changed}, {P.ConversionJson(code: "t-p-to-doc2")} ]"));

        StoredConversion().Definition.Header.Copy.Should().BeEmpty();
        var items = IntegrationItems.TryParse(Row().ItemsJson)!;
        items.Conversions.Should().BeEquivalentTo([P.Conversion, "t-p-to-doc2"]);
        Db(db => db.Set<Conversion>().AsNoTracking().Single(c => c.Key == "t-p-to-doc2").Active).Should().BeTrue();
        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Active, row.Reason);

        // 再下一版拿掉 t-p-to-doc2：只取消登記並停用，不刪（已轉出的目標還靠它追溯）；預覽的影響說明要列出它（審查 T6 必修 3）
        var retiring = await UpgradeOwnerAsync(P.OwnerPackage(version: "1.2.0", conversions: $"[ {changed} ]"));
        Impacts(retiring).Should().ContainKey("integrationItemsRetired", retiring.ToString())
            .WhoseValue.Should().Contain("t-p-to-doc2");
        IntegrationItems.TryParse(Row().ItemsJson)!.Conversions.Should().Equal(P.Conversion);
        Db(db => db.Set<Conversion>().AsNoTracking().Single(c => c.Key == "t-p-to-doc2").Active).Should().BeFalse();
    }

    [Fact]
    public async Task IntegrationConversion_UpgradeChangesTraceWithTargets_Blocked()
    {
        // 審查 T6 必修 4（T48）：已轉出過單據時，新版換明細追溯欄位會讓帳本改讀新欄位、已轉量歸零（6 已轉 4 → 又能轉 6），預覽不能勾、套用被擋
        await SetupAsync();
        var s = await NewSourceAsync();
        var v11 = P.OwnerPackage(version: "1.1.0", fields: P.FieldsWithSecondTrace,
            conversions: $"[ {P.ConversionJson(sourceLineField: "t-doc-line.fromLine2")} ]");
        // 還沒轉出過：同一個新版可以勾（守衛不多擋）
        var (before, staleToken) = await PreviewOwnerAsync(v11);
        before.GetProperty("applicable").GetBoolean().Should().BeTrue(before.ToString());

        await ConvertOkAsync(s, 4);
        var previewRes = await _admin.PostAsJsonAsync($"{Apps}/{P.Owner}/upgrade/preview", new { });
        previewRes.StatusCode.Should().Be(HttpStatusCode.OK, await previewRes.Content.ReadAsStringAsync());
        var preview = await JsonOf(previewRes);
        var item = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == IntegrationItemId);
        item.GetProperty("applicable").GetBoolean().Should().BeFalse(item.ToString());
        item.GetProperty("reason").GetString().Should().Be("conversionInUse");
        item.GetProperty("affectedRecords").GetInt32().Should().Be(1);

        // 套用端也擋（用轉出前取得的預覽 token 硬送，或用新的 token 勾不能勾的項目）
        var lineField = StoredConversion().Definition.Lines!.SourceLineFieldId;
        foreach (var token in new[] { staleToken, preview.GetProperty("token").GetString()! })
            (await ApplyIntegrationAsync(token)).StatusCode.Should().NotBe(HttpStatusCode.OK);
        StoredConversion().Definition.Lines!.SourceLineFieldId.Should().Be(lineField);
        Remaining((await AvailableAsync(_sales, s))!.Value).Should().Be(2);
    }

    [Fact]
    public async Task IntegrationConversion_UpgradeRemovesHeaderSet_StaysActive()
    {
        // 審查 T6 必修 5：新版拿掉 header.set，更新要真的清掉舊的固定值；之後調和（夥伴關閉再開）不得判 Blocked
        var set = """[ { "to": "t-doc.kind", "option": "a" } ]""";
        await SetupAsync(P.OwnerPackage(conversions: $"[ {P.ConversionJson(headerSet: set)} ]"));
        StoredConversion().Definition.Header.Set.Should().ContainSingle();

        await UpgradeOwnerAsync(P.OwnerPackage(version: "1.1.0"));
        (StoredConversion().Definition.Header.Set ?? []).Should().BeEmpty();

        await CloseAsync(P.Partner);
        await ReopenAsync(P.Partner);
        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Active, row.Reason);
        StoredConversion().Active.Should().BeTrue();
    }

    [Fact]
    public async Task IntegrationConversion_WhereOnMasterSymbol_FiltersServiceLines()
    {
        // 審查 T6 建議 3（D-09，pb3 會用的寫法）：整合轉換的明細條件經夥伴明細的品項參照看主檔 item/item.itemType；
        // 調和時主檔符號解析得到（不判 unbound），整合 Active，服務列不出現在可轉清單
        var where = $$"""{ "via": "{{P.Partner}}/p-doc-line.product", "field": "item/item.itemType", "in": ["goods"] }""";
        await SetupAsync(P.OwnerPackage(conversions: $"[ {P.ConversionJson(linesWhere: where)} ]"), P.PartnerPackage(withItem: true));
        StoredConversion().Definition.Lines!.Where.Should().NotBeNull();

        var goods = await ApiTestKit.ItemAsync(_admin, "六角螺絲", type: "實物");
        var service = await ApiTestKit.ItemAsync(_admin, "到府安裝", type: "服務");
        var head = await FieldsByLabel(_admin, P.PDoc);
        var line = await FieldsByLabel(_admin, P.PDocLine);
        object Line(string name, long item) => new { values = new Dictionary<string, object> { [line["item"]] = name, [line["qty"]] = 3m, [line["product"]] = item } };
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{P.PDoc}/records", new
        {
            values = new Dictionary<string, object> { [head["no"]] = "P-002" },
            details = new Dictionary<string, object[]> { [P.PDocLine] = [Line("六角螺絲", goods), Line("到府安裝", service)] }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        var lines = body.GetProperty("details").GetProperty(P.PDocLine).EnumerateArray().Select(l => l.GetProperty("id").GetInt64()).ToList();
        var goodsLine = body.GetProperty("details").GetProperty(P.PDocLine).EnumerateArray()
            .Single(l => l.GetProperty("values").GetProperty(line["item"]).GetString() == "六角螺絲").GetProperty("id").GetInt64();

        // #525：讀者要讀得到品項主檔（條件欄位）才回明細清單；測試套件沒有給業務品項的讀取權，改用管理者看篩選結果
        var available = (await AvailableAsync(_admin, new Source(body.GetProperty("id").GetInt64(), goodsLine)))!.Value;
        available.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("lineId").GetInt64()).Should().Equal(goodsLine);
        lines.Should().HaveCount(2);
        // 一般使用者（業務）讀不到品項主檔：不列明細、說明原因（#525）
        var denied = (await AvailableAsync(_sales, new Source(body.GetProperty("id").GetInt64(), goodsLine)))!.Value;
        denied.GetProperty("allowed").GetBoolean().Should().BeFalse();
        denied.GetProperty("reason").GetString().Should().Be("沒有明細條件欄位的檢視權限");
        denied.TryGetProperty("lines", out _).Should().BeFalse();
    }

    // ---- 套件驗證（D-03、D-15、D-16、TD-01） ----

    [Fact]
    public async Task IntegrationConversion_TargetIsPartner_Rejected()
    {
        // PB1-26
        var body = await RejectedAsync(P.OwnerPackage(conversions: $"[ {P.ConversionJson(target: $"{P.Partner}/p-doc")} ]"));
        body.Should().Contain("integrations[0].conversions[0].target");
    }

    [Fact]
    public async Task IntegrationConversion_SourceFieldNotIntegrationField_Rejected()
    {
        // PB1-27：表頭追溯欄位用擁有者的基本欄位
        var body = await RejectedAsync(P.OwnerPackage(conversions: $"[ {P.ConversionJson(sourceField: "t-doc.memo")} ]"));
        body.Should().Contain("integrations[0].conversions[0].header.sourceField");
    }

    [Fact]
    public async Task IntegrationConversion_SourceLineFieldNotIntegrationField_Rejected()
    {
        var body = await RejectedAsync(P.OwnerPackage(conversions: $"[ {P.ConversionJson(sourceLineField: "t-doc-line.item")} ]"));
        body.Should().Contain("integrations[0].conversions[0].lines.sourceLineField");
    }

    [Fact]
    public async Task IntegrationConversion_SourceNotPartner_Rejected()
    {
        // D-03：只支援「夥伴 → 擁有者」
        var body = await RejectedAsync(P.OwnerPackage(conversions: $"[ {P.ConversionJson(source: "t-doc")} ]"));
        body.Should().Contain("integrations[0].conversions[0].source");
    }

    [Fact]
    public async Task IntegrationConversion_DuplicateCode_Rejected()
    {
        // 代碼與套件內、其他整合內的轉換一起比重複
        var twice = $"[ {P.ConversionJson()}, {P.ConversionJson()} ]";
        (await RejectedAsync(P.OwnerPackage(conversions: twice))).Should().Contain("integrations[0].conversions[1].code");

        var own = $$"""
            [ { "code": "{{P.Conversion}}", "name": { "zh-TW": "自己的轉換" }, "active": true, "source": "t-doc", "target": "t-doc", "sourceStates": [],
                "header": { "sourceField": "t-doc.memo", "copy": [] } } ]
            """;
        (await RejectedAsync(P.OwnerPackage(ownConversions: own))).Should().Contain("integrations[0].conversions[0].code");
    }

    [Fact]
    public async Task IntegrationConversion_SourceStatesNotPartnerOption_Rejected()
    {
        // sourceStates 寫成符號（擁有者或夥伴的限定名）而不是夥伴狀態的選項代號
        var body = await RejectedAsync(P.OwnerPackage(conversions: $"[ {P.ConversionJson(sourceStates: $"[\"{P.Partner}/p-doc.open\"]")} ]"));
        body.Should().Contain("integrations[0].conversions[0].sourceStates");
    }

    [Fact]
    public async Task IntegrationConversion_CopyFromNotPartnerField_Rejected()
    {
        var body = await RejectedAsync(P.OwnerPackage(conversions: $"[ {P.ConversionJson(headerCopyFrom: "t-doc.no")} ]"));
        body.Should().Contain("integrations[0].conversions[0].header.copy");
    }

    [Fact]
    public async Task IntegrationField_RelationDetail_Rejected()
    {
        // D-16：整合欄位的 relation 只收 lineTrace
        var fields = P.Fields.Replace("\"relation\": \"lineTrace\"", "\"relation\": \"detail\"");
        fields.Should().Contain("\"detail\"");
        (await RejectedAsync(P.OwnerPackage(fields: fields))).Should().Contain("relation");
    }

    [Fact]
    public async Task IntegrationField_LineTraceNotReadOnly_Rejected()
    {
        var fields = P.Fields.Replace("\"readOnly\": true, \"showInList\": true, \"relation\"", "\"readOnly\": false, \"showInList\": true, \"relation\"");
        fields.Should().Contain("\"readOnly\": false");
        (await RejectedAsync(P.OwnerPackage(fields: fields))).Should().Contain("lineTrace 欄位必須唯讀");
    }

    [Fact]
    public async Task Format12_IntegrationConversions_Rejected()
    {
        var fields = P.Fields.Replace(", \"relation\": \"lineTrace\"", "");
        var body = await RejectedAsync(P.OwnerPackage(formatVersion: 12, fields: fields));
        body.Should().Contain("formatVersion 13 才支援 conversions");
    }

    [Fact]
    public async Task Format12_IntegrationFieldRelation_Rejected()
    {
        var body = await RejectedAsync(P.OwnerPackage(formatVersion: 12, conversions: "[]"));
        body.Should().Contain("formatVersion 13 才支援 lineTrace");
    }
}
