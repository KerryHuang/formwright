using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesConversion;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 轉換的表頭一致欄位 header.same（s2g2 設計 C-18、T-G18 第 2、3 步的平台版）：目標表頭的一致欄位必須等於原單；
/// 原單有未刪除、未取消的下游時不能改來源欄位（409 HeaderSameLocked）。格式 19 以下帶 header.same 整份拒絕。
/// 內建出貨單、進貨單過帳後唯讀，改不到原單，所以 409 這一支用測試套件（原單可編輯）驗。
/// </summary>
public partial class IntegrationConversionTests
{
    private static string SameConversion() =>
        P.ConversionJson().Replace("\"to\": \"t-doc.memo\" } ]", "\"to\": \"t-doc.memo\" } ], \"same\": [\"t-doc.memo\"]");

    [Fact]
    public async Task HeaderSame_Format19Rejected()
    {
        await ImportOkAsync(P.PartnerPackage());
        var body = await RejectedAsync(P.OwnerPackage(formatVersion: 19, conversions: $"[ {SameConversion()} ]"));
        body.Should().Contain("header.same");
    }

    [Fact]
    public async Task HeaderSame_TargetMismatch400_SourceChangeLocked409_FreeAfterTargetDeleted()   // T-G18 第 2、3 步（平台）
    {
        await SetupAsync(P.OwnerPackage(formatVersion: 20, conversions: $"[ {SameConversion()} ]"));
        var s = await NewSourceAsync();
        var target = await ConvertOkAsync(s, 2);
        var tHead = await FieldsByLabel(_admin, P.TDoc);
        var pHead = await FieldsByLabel(_admin, P.PDoc);

        async Task<HttpResponseMessage> SetAsync(long id, string key, string value)
        {
            var current = await GetAsync(id);
            return await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
            {
                values = new Dictionary<string, object> { [key] = value }, rowVersion = current.GetProperty("rowVersion").GetString()
            });
        }

        var mismatch = await SetAsync(target, tHead["memo"], "別的備註");
        var body = SalesRig.Text(await mismatch.Content.ReadAsStringAsync());
        mismatch.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("必須和原單相同");

        var locked = await SetAsync(s.Id, pHead["memo"], "改了備註");
        body = SalesRig.Text(await locked.Content.ReadAsStringAsync());
        locked.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("已經有下游").And.Contain("HeaderSameLocked");

        var rowVersion = (await GetAsync(target)).GetProperty("rowVersion").GetString();
        (await _admin.DeleteAsync($"{Base}/records/{target}?rowVersion={rowVersion}")).IsSuccessStatusCode.Should().BeTrue();
        (await SetAsync(s.Id, pHead["memo"], "改了備註")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private const string PokeTarget = "tow-poke-a", PokeSource = "tow-poke-b";

    /// <summary>
    /// 審查 M1：擁有者多兩張觸發單。t-poke-a 新增時，事件把它參照的目標單 memo 改掉（下游不等於來源）；
    /// t-poke-b 新增時，整合事件把它參照的來源單 memo 改掉（來源有下游時改一致欄位）。
    /// </summary>
    private static string PokePackage()
    {
        var p = JsonNode.Parse(P.OwnerPackage(formatVersion: 20, conversions: $"[ {SameConversion()} ]"))!;
        static JsonNode Module(string code, string key, string field) => JsonNode.Parse($$"""
            { "code": "{{code}}", "key": "{{key}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": {} }{{field}} ] } ] }
            """)!;
        p["modules"]!.AsArray().Add(Module("t-poke-a", PokeTarget,
            """, { "code": "doc", "type": "reference", "label": { "zh-TW": "doc" }, "config": { "refTarget": { "kind": "module", "key": "t-doc" } } }"""));
        p["modules"]!.AsArray().Add(Module("t-poke-b", PokeSource, ""));
        p["events"] = JsonNode.Parse("""
            [ { "code": "poke-target", "name": { "zh-TW": "改目標備註" }, "active": true, "source": "t-poke-a",
                "trigger": { "on": "create" }, "when": null,
                "effects": [ { "code": "m", "kind": "update", "target": "t-doc", "via": "t-poke-a.doc",
                               "set": [ { "to": "t-doc.memo", "const": "事件改的" } ] } ] } ]
            """);
        var integration = p["integrations"]![0]!;
        integration["fields"]!.AsArray().Add(JsonNode.Parse($$"""
            { "module": "t-poke-b", "block": "main", "code": "src", "type": "reference", "label": { "zh-TW": "src" },
              "config": { "refTarget": { "kind": "module", "app": "{{P.Partner}}", "key": "p-doc" } } }
            """));
        integration["events"] = JsonNode.Parse($$"""
            [ { "code": "poke-source", "name": { "zh-TW": "改來源備註" }, "active": true, "source": "t-poke-b",
                "trigger": { "on": "create" }, "when": null,
                "effects": [ { "code": "m", "kind": "update", "target": "{{P.Partner}}/p-doc", "via": "t-poke-b.src",
                               "set": [ { "to": "{{P.Partner}}/p-doc.memo", "const": "事件改的" } ] } ] } ]
            """);
        return p.ToJsonString();
    }

    [Fact]
    public async Task HeaderSame_EventWritesTarget_Mismatch400_RolledBack()   // 審查 M1：事件改下游一致欄位
    {
        await SetupAsync(PokePackage());
        Grant(PokeTarget);
        var s = await NewSourceAsync();
        var target = await ConvertOkAsync(s, 2);
        var tHead = await FieldsByLabel(_admin, P.TDoc);
        var poke = await FieldsByLabel(_admin, PokeTarget);

        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{PokeTarget}/records", new
        {
            values = new Dictionary<string, object> { [poke["no"]] = "A-1", [poke["doc"]] = target }
        });
        var body = SalesRig.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("必須和原單相同");
        (await GetAsync(target)).GetProperty("values").GetProperty(tHead["memo"]).GetString().Should().Be("夥伴備註", "整筆回滾");
        Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count(r => r.ModuleId == db.Set<Module>().Single(m => m.Key == PokeTarget).Id)).Should().Be(0);
    }

    [Fact]
    public async Task HeaderSame_EventWritesSource_Locked409_RolledBack()   // 審查 M1：事件改有下游的來源一致欄位
    {
        await SetupAsync(PokePackage());
        Grant(PokeSource);
        var s = await NewSourceAsync();
        await ConvertOkAsync(s, 2);
        var pHead = await FieldsByLabel(_admin, P.PDoc);
        var poke = await FieldsByLabel(_admin, PokeSource);

        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{PokeSource}/records", new
        {
            values = new Dictionary<string, object> { [poke["no"]] = "B-1", [poke["src"]] = s.Id }
        });
        var body = SalesRig.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("已經有下游").And.Contain("HeaderSameLocked");
        (await GetAsync(s.Id)).GetProperty("values").GetProperty(pHead["memo"]).GetString().Should().Be("夥伴備註", "整筆回滾");
        Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count(r => r.ModuleId == db.Set<Module>().Single(m => m.Key == PokeSource).Id)).Should().Be(0);
    }

    /// <summary>
    /// #637：事件改下游或來源的一致欄位被擋時，業務看不到那個欄位就不收到它的名稱與鍵；狀態碼照舊，看得到的人訊息不變。
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task V637_HeaderSame_EventWrite_NamesTheFieldOnlyWhenVisible(bool writesTarget, bool visible)
    {
        await SetupAsync(PokePackage());
        Grant(writesTarget ? PokeTarget : PokeSource);
        var s = await NewSourceAsync();
        var target = await ConvertOkAsync(s, 2);
        var memo = (await FieldsByLabel(_admin, writesTarget ? P.TDoc : P.PDoc))["memo"];
        var poke = await FieldsByLabel(_admin, writesTarget ? PokeTarget : PokeSource);
        if (!visible) VisibilityTestKit.HideField(_app, long.Parse(memo[2..]), "sales");

        var res = await _sales.PostAsJsonAsync($"{Base}/modules/{(writesTarget ? PokeTarget : PokeSource)}/records", new
        {
            values = new Dictionary<string, object> { [poke["no"]] = "X-1", [poke[writesTarget ? "doc" : "src"]] = writesTarget ? target : s.Id }
        });

        var body = SalesRig.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(writesTarget ? HttpStatusCode.BadRequest : HttpStatusCode.Conflict, body);
        if (!writesTarget) body.Should().Contain("已經有下游").And.Contain("HeaderSameLocked");
        if (visible) body.Should().Contain("memo");
        else body.Should().NotContain("memo").And.NotContain($"\"{memo}\"")
            .And.Contain(writesTarget ? "有欄位和本單目前的資料不符，無法存檔" : "沒有權限查看的欄位");
    }
}
