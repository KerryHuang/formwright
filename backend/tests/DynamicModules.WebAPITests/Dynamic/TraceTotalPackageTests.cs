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
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTraceTotal;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 履約欄位的套件與整合層（s2e 設計 §4.4、§5.1；驗收 T-A1(4)、T-A5、T-A7(3)、T-A10、T-A14(1)(3)(4)）。
/// 測試積木包見 <see cref="AppTestPackagesTraceTotal"/>：目標擁有者 test-tt-owner、來源積木包 test-tt-partner。
/// </summary>
[Trait("Category", "Postgres")]
public partial class TraceTotalPackageTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private TestApp _app = new();
    private HttpClient _admin;

    public TraceTotalPackageTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private Task<HttpResponseMessage> ImportAsync(string json) =>
        _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    private async Task<string> RejectedAsync(string json)
    {
        var res = await ImportAsync(json);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return body;
    }

    [Fact]
    public async Task SumIsTraceTotalField_MessageFollowsLocale()   // #203：.sum 指向履約欄位的套件驗證訊息走四語鍵
    {
        const string plain = "{ \"code\": \"qty\", \"type\": \"decimal\", \"label\": { \"zh-TW\": \"qty\" }, \"config\": { \"scale\": 3 } } ] } ] },";
        var json = P.PartnerPackage();
        json.Should().Contain(plain);
        json = json.Replace(plain, plain.Replace("\"scale\": 3 }", $$"""
            "scale": 3, "readOnly": true, "traceTotal": { "manual": "none", "accepts": [ { "app": "{{P.Owner}}", "integration": "x" } ] } }
            """.Trim()));
        async Task<string> BodyAsync(string? locale)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"{Apps}/packages/import") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if (locale is not null) req.Headers.Add("X-Locale", locale);
            var res = await _admin.SendAsync(req);
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            return body;
        }
        (await BodyAsync(null)).Should().Contain("hand-line.qty 是履約欄位，不能當其他履約來源的合計");
        var en = await BodyAsync("en-US");
        en.Should().Contain("hand-line.qty is a fulfillment field and cannot be the total of another fulfillment source").And.NotContain("是履約欄位，不能當");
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

    private Task<HttpResponseMessage> ReopenAsync(string app) => _admin.PostAsync($"{Apps}/{app}/reopen", null);

    private async Task SetIntegrationAsync(bool enabled)
    {
        var res = await _admin.PutAsJsonAsync($"{Apps}/{P.Partner}/integrations/{P.Integration}", new { enabled });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task DeleteAppAsync(string app)
    {
        var check = await JsonOf(await _admin.GetAsync($"{Apps}/{app}/delete-check"));
        var res = await _admin.DeleteAsync($"{Apps}/{app}?purged={check.GetProperty("purgedTotal").GetInt32()}");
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

    private void SoftDelete(params string[] moduleKeys) => Db(db =>
    {
        var ids = db.Set<Module>().Where(m => moduleKeys.Contains(m.Key)).Select(m => m.Id).ToList();
        foreach (var r in db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(r => ids.Contains(r.ModuleId)).ToList()) r.DeleteFlag = true;
        return 0;
    });

    private int Sources() => Db(db => db.Set<TraceTotalSource>().Count());

    private void Grant(string moduleKey) => Db(db =>
    {
        var code = db.Set<Module>().Single(m => m.Key == moduleKey).ProgramCode;
        var granted = db.Set<GroupProgramPrivilege>().Where(x => x.ProgramCode == code).Select(x => x.GroupId).ToHashSet();
        foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList().Where(g => !granted.Contains(g.Id)))
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
            {
                GroupId = group.Id, ProgramCode = code, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true, CanPrint = true, CanAmt = true
            });
        return 0;
    });

    /// <summary>開兩邊並啟用整合；<paramref name="partnerFirst"/> 時先開來源積木包。</summary>
    private async Task SetupAsync(bool partnerFirst = false, string? owner = null, string? partner = null)
    {
        await ImportOkAsync(owner ?? P.OwnerPackage());
        await ImportOkAsync(partner ?? P.PartnerPackage());
        foreach (var id in partnerFirst ? new[] { P.Partner, P.Owner } : [P.Owner, P.Partner]) await OpenAsync(id);
        await SetIntegrationAsync(true);
        foreach (var m in new[] { P.Plan, P.PlanLine, P.Hand, P.HandLine, P.Task }) Grant(m);
    }

    private sealed record PlanDoc(long Id, long Line);

    private async Task<PlanDoc> PlanAsync(decimal qty = 10)
    {
        var head = await FieldsByLabel(_admin, P.Plan);
        var line = await FieldsByLabel(_admin, P.PlanLine);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{P.Plan}/records", new
        {
            values = new Dictionary<string, object> { [head["no"]] = "PL-1" },
            details = new Dictionary<string, object[]> { [P.PlanLine] = [new { values = new Dictionary<string, object> { [line["item"]] = "零件", [line["qty"]] = qty } }] }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        return new PlanDoc(body.GetProperty("id").GetInt64(), body.GetProperty("details").GetProperty(P.PlanLine)[0].GetProperty("id").GetInt64());
    }

    /// <summary>交付單（草稿）一列；<paramref name="post"/> 時轉已交付。回單據 Id。</summary>
    private async Task<long> HandAsync(long planLine, decimal qty, bool post = true)
    {
        var head = await FieldsByLabel(_admin, P.Hand);
        var line = await FieldsByLabel(_admin, P.HandLine);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{P.Hand}/records", new
        {
            values = new Dictionary<string, object> { [head["no"]] = "H-1" },
            details = new Dictionary<string, object[]>
            {
                [P.HandLine] = [new { values = new Dictionary<string, object> { [line["item"]] = "零件", [line["planLine"]] = planLine, [line["qty"]] = qty } }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();
        if (post) (await SetHandStatusAsync(id, "posted")).StatusCode.Should().Be(HttpStatusCode.OK);
        return id;
    }

    private async Task<HttpResponseMessage> SetHandStatusAsync(long id, string option)
    {
        var head = await FieldsByLabel(_admin, P.Hand);
        var index = Array.IndexOf(["draft", "posted", "void"], option);
        var key = head["status"];
        var optionId = Db(db =>
        {
            var fieldId = db.Set<Field>().Single(f => f.Key == key).Id;
            return db.Set<FieldOption>().Where(o => o.FieldId == fieldId).OrderBy(o => o.Sequence).ThenBy(o => o.Id).ToList()[index].Id;
        });
        var rv = (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("rowVersion").GetString();
        return await _admin.PutAsJsonAsync($"{Base}/records/{id}", new { values = new Dictionary<string, object> { [head["status"]] = $"opt_{optionId}" }, rowVersion = rv });
    }

    private async Task<decimal?> SavedAsync(PlanDoc p, string code)
    {
        var line = await FieldsByLabel(_admin, P.PlanLine);
        var stored = Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Single(r => r.Id == p.Line).ValuesJson);
        var values = JsonDocument.Parse(stored).RootElement;
        return values.TryGetProperty(line[code], out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
    }

    private async Task<List<string>> ManualAsync(PlanDoc p)
    {
        var row = (await JsonOf(await _admin.GetAsync($"{Base}/records/{p.Id}"))).GetProperty("details").GetProperty(P.PlanLine)[0];
        return row.GetProperty("manualTraceFields").EnumerateArray().Select(x => x.GetString()!).ToList();
    }

    private async Task<HttpResponseMessage> SetGotAsync(PlanDoc p, decimal value)
    {
        var line = await FieldsByLabel(_admin, P.PlanLine);
        var head = await JsonOf(await _admin.GetAsync($"{Base}/records/{p.Id}"));
        var row = head.GetProperty("details").GetProperty(P.PlanLine)[0];
        return await _admin.PutAsJsonAsync($"{Base}/records/{p.Id}", new
        {
            values = new { }, rowVersion = head.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [P.PlanLine] = [new { id = p.Line, rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [line["got"]] = value } }]
            }
        });
    }

    [Fact]
    public async Task Package_TraceTotalShapeAndPlacement_Rejected()   // T-A1(1)(4)
    {
        (await RejectedAsync(P.OwnerPackage(formatVersion: 14))).Should().Contain("config.traceTotal 要 formatVersion 15");
        (await RejectedAsync(P.OwnerPackage(accepts: "[]"))).Should().Contain("accepts 至少要有一個");
        (await RejectedAsync(P.OwnerPackage().Replace("\"scale\": 3, \"readOnly\": true,", "\"scale\": 3,"))).Should().Contain("履約欄位必須唯讀");
        (await RejectedAsync(P.OwnerPackage().Replace("\"max\": { \"field\": \"qty\" }", "\"max\": { \"field\": \"item\" }"))).Should().Contain("max.field");
        (await RejectedAsync(P.PartnerPackage(formatVersion: 14))).Should().Contain("15");
        (await RejectedAsync(P.PartnerPackage(traceTotals: $$"""[ { "target": "{{P.Owner}}/plan-line.got", "module": "hand-line", "trace": "task.planLine", "sum": "hand-line.qty" } ]""")))
            .Should().Contain(".trace:");
        (await RejectedAsync(P.PartnerPackage(traceTotals: """[ { "target": "other/plan-line.got", "module": "hand-line", "trace": "hand-line.planLine", "sum": "hand-line.qty" } ]""")))
            .Should().Contain(".target:");
        (await RejectedAsync(P.PartnerPackage(traceTotals: $$"""[ { "target": "{{P.Owner}}/plan-line.got", "module": "hand-line", "trace": "hand-line.planLine", "sum": "hand-line.item" } ]""")))
            .Should().Contain(".sum:");
        (await RejectedAsync(P.PartnerPackage(traceTotals: $$"""[ { "target": "{{P.Owner}}/plan-line.got", "module": "hand-line", "trace": "hand-line.planLine", "sum": "hand-line.qty", "states": ["nope"] } ]""")))
            .Should().Contain(".states:");
    }

    [Fact]
    public async Task LineOptions_IntegrationSuspended_404()   // T-A2：欄位所屬整合 Suspended 時 404（審查 M5）
    {
        await SetupAsync();
        var pickId = await FieldIdAsync(P.Task, "planLine");
        (await _admin.GetAsync($"{Base}/fields/{pickId}/line-options")).StatusCode.Should().Be(HttpStatusCode.OK);
        await CloseAsync(P.Owner);
        Row().Status.Should().Be(IntegrationStatus.Suspended);
        (await _admin.GetAsync($"{Base}/fields/{pickId}/line-options")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task LineOptions_IntegrationNotRunningByDerivation_404()   // 審查建議 10：挑選端點和基準量開放用同一份「運作中」推導
    {
        await SetupAsync();
        var pickId = await FieldIdAsync(P.Task, "planLine");
        (await _admin.GetAsync($"{Base}/fields/{pickId}/line-options")).StatusCode.Should().Be(HttpStatusCode.OK);
        // 夥伴模組不在（直接改庫，不經調和）：儲存的狀態仍是 Active，推導已不是運作中
        Db(db => db.Set<Module>().Single(m => m.Key == P.Plan).Status = ModuleStatus.Inactive);
        Row().Status.Should().Be(IntegrationStatus.Active);
        (await _admin.GetAsync($"{Base}/fields/{pickId}/line-options")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>夥伴的交付明細 qty 本身宣告成履約欄位（唯讀小數、在明細模組，形狀合法）。</summary>
    private static string PartnerWithTraceTotalQty() => P.PartnerPackage().Replace(
        "{ \"code\": \"qty\", \"type\": \"decimal\", \"label\": { \"zh-TW\": \"qty\" }, \"config\": { \"scale\": 3 } }",
        $$"""{ "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3, "readOnly": true, "traceTotal": { "manual": "none", "accepts": [ { "app": "{{P.Owner}}", "integration": "x" } ] } } }""");

    [Fact]
    public async Task Package_SumIsTraceTotal_Rejected()   // 審查 M4：履約欄位不能當其他來源的 sum（§4.4「其他」）
    {
        PartnerWithTraceTotalQty().Should().NotBe(P.PartnerPackage());
        (await RejectedAsync(PartnerWithTraceTotalQty())).Should().Contain(".sum:").And.Contain("履約欄位");
    }

    [Fact]
    public async Task Reconcile_SumBecameTraceTotal_Unbound()   // 審查 M4：調和時 sum 是履約欄位（定義後才變成）→ 整合不綁、不建來源列
    {
        await ImportOkAsync(P.OwnerPackage());
        await ImportOkAsync(P.PartnerPackage());
        await OpenAsync(P.Owner);
        await OpenAsync(P.Partner);
        var qtyKey = (await FieldsByLabel(_admin, P.HandLine))["qty"];
        Db(db =>
        {
            var lineId = db.Set<Module>().Single(m => m.Key == P.HandLine).Id;
            var qty = db.Set<Field>().Single(f => f.Key == qtyKey && f.ModuleId == lineId);
            qty.Config = qty.Config with { ReadOnly = true, TraceTotal = new TraceTotalConfig(TraceTotalConfig.None, null, null, [new(P.Owner, "x")]) };
            return 0;
        });
        await _admin.PutAsJsonAsync($"{Apps}/{P.Partner}/integrations/{P.Integration}", new { enabled = true });
        Row().Status.Should().NotBe(IntegrationStatus.Active);
        Sources().Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Install_EitherOrder_ActiveWithSources(bool partnerFirst)   // T-A5(3)
    {
        await SetupAsync(partnerFirst);
        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
        Sources().Should().Be(2);
        var p = await PlanAsync();
        await HandAsync(p.Line, 4);
        (await SavedAsync(p, "got")).Should().Be(4);
    }

    [Fact]
    public async Task Install_NotAccepted_Blocked()   // T-A5(1)
    {
        await SetupAsync(owner: P.OwnerPackage(accepts: """[ { "app": "someone-else", "integration": "x" } ]"""));
        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Blocked);
        row.Reason.Should().Contain("沒有接受這個整合當來源");
        Sources().Should().Be(0);
        // 接受清單改好後重試 → Active
        Db(db =>
        {
            foreach (var f in db.Set<Field>().ToList().Where(f => f.Config.TraceTotal is not null))
                f.Config = f.Config with { TraceTotal = f.Config.TraceTotal! with { Accepts = [new(P.Partner, P.Integration)] } };
            return 0;
        });
        (await _admin.PostAsync($"{Apps}/{P.Partner}/integrations/{P.Integration}/retry", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
        Sources().Should().Be(2);
    }

    [Fact]
    public async Task ActiveSource_LocksBaseline_DisabledReopens()   // T-A5(4)、T-A7(3)
    {
        await SetupAsync();
        var p = await PlanAsync();
        await HandAsync(p.Line, 4);
        (await SetGotAsync(p, 6)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ManualAsync(p)).Should().BeEmpty("有 Active 來源");   // T-A7(4)
        await SetIntegrationAsync(false);
        (await ManualAsync(p)).Should().Equal((await FieldsByLabel(_admin, P.PlanLine))["got"]);   // made 是 none，不列
        Row().Status.Should().Be(IntegrationStatus.Disabled);
        Sources().Should().Be(2);
        (await SetGotAsync(p, 6)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SavedAsync(p, "got")).Should().Be(6);   // 基準量 2 ＋ 已交付 4
    }

    [Fact]
    public async Task OwnerClosed_NoWriteBack_ReopenRecomputes()   // T-A10
    {
        await SetupAsync();
        var p = await PlanAsync();
        var draft = await HandAsync(p.Line, 4, post: false);
        await CloseAsync(P.Owner);
        (await SetHandStatusAsync(draft, "posted")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SavedAsync(p, "got") ?? 0).Should().Be(0);
        var res = await ReopenAsync(P.Owner);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await SavedAsync(p, "got")).Should().Be(4);
    }

    [Fact]
    public async Task Reopen_DependencyBroken_409AndStaysClosed()   // T-A10：依賴失效時重開 409 並說明原因、擁有者仍關閉（審查 M5）
    {
        await SetupAsync();
        var p = await PlanAsync();
        await HandAsync(p.Line, 4);
        await CloseAsync(P.Owner);
        // 改來源列的 Id 會被重開時的調和照宣告修好，所以讓 sum 欄位本身停用（調和不看它的狀態，重算時才讀不到）
        var qtyKey = (await FieldsByLabel(_admin, P.HandLine))["qty"];
        Db(db => db.Set<Field>().Single(f => f.Key == qtyKey).Status = FieldStatus.Inactive);
        var res = await ReopenAsync(P.Owner);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await res.Content.ReadAsStringAsync()).Should().Contain("履約計算的設定已失效（欄位「qty」）");
        Db(db => db.Set<App>().Single(a => a.Key == P.Owner).Status).Should().Be(AppStatus.Closed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloseBoth_ReopenEitherOrder_SameValues(bool ownerFirst)   // T-A10：兩邊都關閉後兩種重開順序結果相同（審查 M5；整合夥伴不是 requires 依賴，連帶關閉不會關到它，所以分別關閉）
    {
        await SetupAsync();
        var p = await PlanAsync();
        await HandAsync(p.Line, 4);
        await CloseAsync(P.Partner);
        await CloseAsync(P.Owner);
        // 關閉期間來源事實變了（夾具直接改交付量 4 → 6），重開後要算回 6
        var qtyKey = (await FieldsByLabel(_admin, P.HandLine))["qty"];
        Db(db =>
        {
            foreach (var r in db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(r => r.ValuesJson.Contains(qtyKey)).ToList())
                r.ValuesJson = r.ValuesJson.Replace($"\"{qtyKey}\":4", $"\"{qtyKey}\":6");
            return 0;
        });
        foreach (var app in ownerFirst ? new[] { P.Owner, P.Partner } : [P.Partner, P.Owner])
        {
            var res = await ReopenAsync(app);
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        }
        Row().Status.Should().Be(IntegrationStatus.Active);
        (await SavedAsync(p, "got")).Should().Be(6);
    }

    [Fact]
    public async Task DeletePartner_SourcesRemovedAndRecomputed()   // T-A14(3)
    {
        await SetupAsync();
        var p = await PlanAsync();
        await HandAsync(p.Line, 4);
        (await SavedAsync(p, "got")).Should().Be(4);
        SoftDelete(P.Hand, P.HandLine);   // 夾具：單據直接標刪除（不經寫入，履約量還留著 4），刪積木包時才重算
        (await SavedAsync(p, "got")).Should().Be(4);
        await CloseAsync(P.Partner);
        await DeleteAppAsync(P.Partner);
        Sources().Should().Be(0);
        (await SavedAsync(p, "got")).Should().Be(0);
    }

    [Fact]
    public async Task DeleteOwner_AfterPartner_BaselinesRemoved()   // T-A14(1)：夥伴還引用擁有者時既有守衛擋刪除，所以先刪夥伴
    {
        await SetupAsync();
        await SetIntegrationAsync(false);
        var p = await PlanAsync();
        (await SetGotAsync(p, 3)).StatusCode.Should().Be(HttpStatusCode.OK);
        Db(db => db.Set<TraceTotalBaseline>().Count()).Should().Be(1);
        await CloseAsync(P.Partner);
        await DeleteAppAsync(P.Partner);
        Sources().Should().Be(0);
        (await SavedAsync(p, "got")).Should().Be(3);   // 基準量還在
        SoftDelete(P.Plan, P.PlanLine);
        await CloseAsync(P.Owner);
        await DeleteAppAsync(P.Owner);
        Db(db => db.Set<TraceTotalBaseline>().Count()).Should().Be(0);
    }

    [Fact]
    public async Task SourcesAddedLater_RecomputedWithoutBoundCheck()   // T-A14(4)
    {
        await SetupAsync();
        var p = await PlanAsync(qty: 3);
        await HandAsync(p.Line, 3);
        // 夾具：拿掉來源列、把已交付量改大（超過上限），再重試調和 → 來源列寫回、同一交易重算，照實寫回、不失敗
        Db(db =>
        {
            db.Set<TraceTotalSource>().RemoveRange(db.Set<TraceTotalSource>());
            var line = db.Set<Field>().AsNoTracking().ToList().Single(f => f.Config.TraceTotal?.MaxFieldId is not null);
            return 0;
        });
        var qtyKey = (await FieldsByLabel(_admin, P.HandLine))["qty"];
        Db(db =>
        {
            foreach (var r in db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(r => r.ValuesJson.Contains(qtyKey)).ToList())
                r.ValuesJson = r.ValuesJson.Replace($"\"{qtyKey}\":3", $"\"{qtyKey}\":5");
            return 0;
        });
        (await _admin.PostAsync($"{Apps}/{P.Partner}/integrations/{P.Integration}/retry", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        Sources().Should().Be(2);
        (await SavedAsync(p, "got")).Should().Be(5);
    }

    private async Task<long> FieldIdAsync(string module, string label) =>
        long.Parse((await FieldsByLabel(_admin, module))[label].Substring(2));

    private async Task<HttpResponseMessage> DeactivateAsync(string module, string label) =>
        await _admin.PutAsJsonAsync($"{Base}/fields/{await FieldIdAsync(module, label)}/status", new { status = "Inactive" });

    /// <summary>取現有狀態流程、改 states 後存回。</summary>
    private async Task<HttpResponseMessage> EditWorkflowAsync(string module, Action<JsonArray> edit)
    {
        var wf = JsonNode.Parse(await _admin.GetStringAsync($"{Base}/modules/{module}/workflow"))!.AsObject();
        edit(wf["states"]!.AsArray());
        return await _admin.PutAsJsonAsync($"{Base}/modules/{module}/workflow", new
        {
            statusFieldId = wf["statusFieldId"]!.GetValue<long>(), initialOptionId = wf["initialOptionId"]!.GetValue<long>(),
            states = wf["states"], transitions = wf["transitions"]
        });
    }

    [Fact]
    public async Task ReferencedFields_Protected()   // T-A9(1)
    {
        await SetupAsync();
        foreach (var (module, label) in new[] { (P.HandLine, "qty"), (P.HandLine, "planLine"), (P.PlanLine, "qty"), (P.Task, "amount"), (P.Task, "name") })
        {
            var res = await DeactivateAsync(module, label);
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{module}.{label}");
            (await res.Content.ReadAsStringAsync()).Should().Contain("履約計算引用");
        }
        var check = await _admin.GetStringAsync($"{Base}/fields/{await FieldIdAsync(P.HandLine, "qty")}/delete-check");
        check.Should().Contain("traceTotalSource");
        check = await _admin.GetStringAsync($"{Base}/fields/{await FieldIdAsync(P.Task, "name")}/delete-check");
        check.Should().Contain("lineTraceDerive");
    }

    [Fact]
    public async Task StateModule_CountingChanges_Rejected()   // T-A9(2)(3)
    {
        await SetupAsync();
        // explicit（只算 posted）：改 posted 的取消旗標擋、改 draft 的放行
        var posted = await EditWorkflowAsync(P.Hand, states => { states[1]!["cancelled"] = true; states[1]!["readOnly"] = true; });
        posted.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await posted.Content.ReadAsStringAsync()).Should().Contain("履約計算引用");
        (await EditWorkflowAsync(P.Hand, states => states[0]!["editable"] = true)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _admin.DeleteAsync($"{Base}/modules/{P.Hand}/workflow")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // 刪狀態（void）
        (await EditWorkflowAsync(P.Hand, states => states.RemoveAt(2))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<JsonElement> ConversionLineAsync(PlanDoc p)
    {
        var res = await _admin.GetAsync($"{Base}/records/{p.Id}/conversions");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).EnumerateArray().Single(c => c.GetProperty("key").GetString() == P.Conversion).GetProperty("lines")[0];
    }

    private Task<HttpResponseMessage> ConvertAsync(PlanDoc p, decimal qty) =>
        _admin.PostAsJsonAsync($"{Base}/records/{p.Id}/conversions/{P.Conversion}/convert", new { lines = new[] { new { sourceLineId = p.Line, quantity = qty } } });

    /// <summary>來源 10、基準量 6：整合停用時記基準量，再啟用。</summary>
    private async Task<PlanDoc> BaselineSixAsync(string conversion)
    {
        await SetupAsync(partner: P.PartnerPackage(conversions: $"[ {conversion} ]"));
        Grant(P.Hand);
        await SetIntegrationAsync(false);
        var p = await PlanAsync(10);
        (await SetGotAsync(p, 6)).StatusCode.Should().Be(HttpStatusCode.OK);
        await SetIntegrationAsync(true);
        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
        return p;
    }

    [Fact]
    public async Task Fulfills_RemainingDeductsBaseline()   // T-A11 前段
    {
        var p = await BaselineSixAsync(P.ConversionJson());
        var line = await ConversionLineAsync(p);
        line.GetProperty("remaining").GetDecimal().Should().Be(4);
        line.GetProperty("maxQuantity").GetDecimal().Should().Be(4);
        (await ConvertAsync(p, 5)).IsSuccessStatusCode.Should().BeFalse();
        var ok = await ConvertAsync(p, 4);
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Fulfills_Tolerance_MaxUsesPercent()   // T-A11 比例
    {
        var p = await BaselineSixAsync(P.ConversionJson(tolerance: 5));
        var line = await ConversionLineAsync(p);
        line.GetProperty("remaining").GetDecimal().Should().Be(4);
        line.GetProperty("maxQuantity").GetDecimal().Should().Be(4.5m);
    }

    [Fact]
    public async Task NoFulfills_RemainingIgnoresBaseline()   // T-A11 沒有 fulfills
    {
        var p = await BaselineSixAsync(P.ConversionJson(fulfills: null));
        (await ConversionLineAsync(p)).GetProperty("remaining").GetDecimal().Should().Be(10);
    }

    [Fact]
    public async Task Fulfills_BaselineRaisedOverDraft_Conflict()   // T-A11 草稿 10 存在時改基準量
    {
        await SetupAsync(partner: P.PartnerPackage(conversions: $"[ {P.ConversionJson()} ]"));
        Grant(P.Hand);
        var p = await PlanAsync(10);
        (await ConvertAsync(p, 10)).StatusCode.Should().Be(HttpStatusCode.Created);   // 草稿，不計入 got（只算 posted）
        await SetIntegrationAsync(false);
        var res = await SetGotAsync(p, 6);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());   // 佔量 16 > 10
    }

    // ---- 鐵則 3：和銷售無關的積木包跑完整機制（套件宣告 → 整合安裝 → 執行期）----

    [Fact]
    public async Task LockedUpstream_RetargetOrClearDownstreamTrace_409()   // T-A13(1) API 層：改掛、清空（審查 M5，替既有實作補測）
    {
        await SetupAsync();
        var p1 = await PlanAsync();
        var p2 = await PlanAsync();
        var task = (await TaskAsync(p1.Line, 2)).GetProperty("id").GetInt64();
        (await SetPlanStatusAsync(p1.Id, "done")).StatusCode.Should().Be(HttpStatusCode.OK);
        var pick = (await FieldsByLabel(_admin, P.Task))["planLine"];
        async Task<HttpResponseMessage> SetPickAsync(object? value)
        {
            var rv = (await JsonOf(await _admin.GetAsync($"{Base}/records/{task}"))).GetProperty("rowVersion").GetString();
            return await _admin.PutAsJsonAsync($"{Base}/records/{task}", new { values = new Dictionary<string, object?> { [pick] = value }, rowVersion = rv });
        }
        foreach (var value in new object?[] { p2.Line, null })
        {
            var res = await SetPickAsync(value);
            res.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await res.Content.ReadAsStringAsync()).Should().Contain("上游單據已結案");
        }
        (await SavedAsync(p1, "made")).Should().Be(2);   // 整筆回滾、履約不變
        (await SetPlanStatusAsync(p1.Id, "open")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetPickAsync(p2.Line)).StatusCode.Should().Be(HttpStatusCode.OK);   // T-A13(2) 重開後放行
        (await SavedAsync(p1, "made") ?? 0).Should().Be(0);
        (await SavedAsync(p2, "made")).Should().Be(2);
    }

    private async Task<HttpResponseMessage> SetStatusAsync(string module, string[] options, long id, string option)
    {
        var key = (await FieldsByLabel(_admin, module))["status"];
        var optionId = Db(db =>
        {
            var fieldId = db.Set<Field>().Single(f => f.Key == key).Id;
            return db.Set<FieldOption>().Where(o => o.FieldId == fieldId).OrderBy(o => o.Sequence).ThenBy(o => o.Id).ToList()[Array.IndexOf(options, option)].Id;
        });
        var rv = (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("rowVersion").GetString();
        return await _admin.PutAsJsonAsync($"{Base}/records/{id}", new { values = new Dictionary<string, object> { [key] = $"opt_{optionId}" }, rowVersion = rv });
    }

    private Task<HttpResponseMessage> SetPlanStatusAsync(long id, string option) => SetStatusAsync(P.Plan, ["open", "done"], id, option);

    private async Task<JsonElement> TaskAsync(long planLine, decimal amount)
    {
        var f = await FieldsByLabel(_admin, P.Task);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{P.Task}/records", new
        {
            values = new Dictionary<string, object> { [f["no"]] = "T-1", [f["planLine"]] = planLine, [f["amount"]] = amount, [f["name"]] = "送來的值會被覆蓋" }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<HttpResponseMessage> DeleteRecordAsync(long id) =>
        await _admin.DeleteAsync($"{Base}/records/{id}?rowVersion={(await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("rowVersion").GetString()}");

    [Fact]
    public async Task NonSalesPackages_LinePickDeriveLockTraceTotal_EndToEnd()   // 鐵則 3（B-7 分流備忘）
    {
        await SetupAsync();
        var p = await PlanAsync(10);
        var task = await FieldsByLabel(_admin, P.Task);
        var pickId = await FieldIdAsync(P.Task, "planLine");

        // linePick：挑選清單列出委託明細（headerGuard 限 open），顯示 pickerFields
        var page = await JsonOf(await _admin.GetAsync($"{Base}/fields/{pickId}/line-options"));
        page.GetProperty("total").GetInt32().Should().Be(1);
        page.GetProperty("items")[0].GetProperty("label").GetString().Should().Be("PL-1 #1 · 零件");
        page.GetProperty("items")[0].GetProperty("fields").TryGetProperty((await FieldsByLabel(_admin, P.PlanLine))["qty"], out _).Should().BeTrue();

        // derive：表頭與標題由選到的列推得，送來的值被覆蓋
        var created = await TaskAsync(p.Line, 3);
        var values = created.GetProperty("values");
        values.GetProperty(task["plan"]).GetInt64().Should().Be(p.Id);
        values.GetProperty(task["name"]).GetString().Should().Be("零件");

        // traceTotal：作業計入 made（none）、已交付的交付單計入 got（baseline，只算 posted）
        (await SavedAsync(p, "made")).Should().Be(3);
        await HandAsync(p.Line, 4);
        (await SavedAsync(p, "got")).Should().Be(4);

        // locksDownstream：委託單結案後不能刪下游作業；headerGuard 讓挑選清單排除結案的委託單
        (await SetPlanStatusAsync(p.Id, "done")).StatusCode.Should().Be(HttpStatusCode.OK);
        var locked = await DeleteRecordAsync(created.GetProperty("id").GetInt64());
        locked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await locked.Content.ReadAsStringAsync()).Should().Contain("上游單據已結案");
        (await SavedAsync(p, "made")).Should().Be(3);
        (await JsonOf(await _admin.GetAsync($"{Base}/fields/{pickId}/line-options"))).GetProperty("total").GetInt32().Should().Be(0);

        // 重開後刪除放行，made 減少（min = got：made 3 → 0 前已低於下限 4，越界才擋，放行）
        (await SetPlanStatusAsync(p.Id, "open")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await DeleteRecordAsync(created.GetProperty("id").GetInt64())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SavedAsync(p, "made") ?? 0).Should().Be(0);
    }

    [Fact]
    public async Task DeactivatedDownstreamModule_StillGuardsUpstream()   // 審查 M2：停用的下游模組不能讓追溯守衛 fail-open
    {
        await SetupAsync();
        var p = await PlanAsync(10);
        await HandAsync(p.Line, 4);
        (await SetPlanStatusAsync(p.Id, "done")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _admin.PostAsync($"{Base}/modules/{P.HandLine}/deactivate", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        // 結案的委託單還有（停用模組裡的）下游：不能清鎖定下游旗標（刪除另由既有參照守衛擋，不經追溯拓撲）
        var res = await EditWorkflowAsync(P.Plan, states => states[1]!["locksDownstream"] = false);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("還有下游單據");
    }

    // ---- T-A7(7)：兩個 Order 9 階段對調 DI 註冊順序，結果相同 ----

    /// <summary>換一個把轉換數量階段與履約階段的 <see cref="DynamicModules.Application.Common.Behaviors.IWriteStage"/> 註冊順序對調的主機。</summary>
    private void SwapOrderNineStages()
    {
        _app.Dispose();
        _app = new TestApp
        {
            ExtraServices = s =>
            {
                int StageAfter(Type concrete) => s.ToList().FindIndex(d => d.ServiceType == concrete) + 1;
                var conv = StageAfter(typeof(DynamicModules.Application.Dynamic.ConversionService.ConversionQuantityStage));
                var tt = StageAfter(typeof(DynamicModules.Application.Dynamic.TraceService.TraceTotalStage));
                s[conv].ServiceType.Should().Be(typeof(DynamicModules.Application.Common.Behaviors.IWriteStage));
                s[tt].ServiceType.Should().Be(typeof(DynamicModules.Application.Common.Behaviors.IWriteStage));
                (s[conv], s[tt]) = (s[tt], s[conv]);
            }
        };
        _admin = _app.AsUser();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fulfills_BaselineAndConversionCheck_IndependentOfStageOrder(bool swapped)   // T-A7(7)
    {
        if (swapped) SwapOrderNineStages();
        await SetupAsync(partner: P.PartnerPackage(conversions: $"[ {P.ConversionJson()} ]"));
        var p = await PlanAsync(10);
        (await ConvertAsync(p, 4)).StatusCode.Should().Be(HttpStatusCode.Created);   // 草稿 4，不計入 got
        await SetIntegrationAsync(false);
        // 同一請求記基準量：佔量 4 + 6 = 10 放行；再改成 7 → 佔量 11 > 10（轉換數量階段要讀到履約階段同一份基準量後值）
        (await SetGotAsync(p, 6)).StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await SetGotAsync(p, 7);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await SavedAsync(p, "got")).Should().Be(6);
    }

    // ---- T-A11 補：其他來源合計增加、多條轉換的比例 ----

    private const string Integration2 = "fromPlan2";

    /// <summary>來源積木包多一個整合 fromPlan2：作業的第二個可手選追溯 planLine2，作業金額經它計入 got（不經轉換的「其他來源」）。</summary>
    private static string PartnerWithSecondSource(string conversions)
    {
        var node = JsonNode.Parse(P.PartnerPackage(conversions: conversions))!;
        node["integrations"]!.AsArray().Add(JsonNode.Parse($$"""
            { "code": "{{Integration2}}", "name": { "zh-TW": "委託單履約（作業）" },
              "with": [ { "id": "{{P.Owner}}", "modules": ["plan", "plan-line"] } ],
              "fields": [ { "module": "task", "block": "main", "code": "planLine2", "type": "reference", "label": { "zh-TW": "planLine2" },
                  "config": { "relation": "lineTrace", "refTarget": { "kind": "module", "app": "{{P.Owner}}", "key": "plan-line" },
                              "linePick": { "headerGuard": { "field": "{{P.Owner}}/plan.status", "in": ["open"] } } } } ],
              "traceTotals": [ { "target": "{{P.Owner}}/plan-line.got", "module": "task", "trace": "task.planLine2", "sum": "task.amount" } ] }
            """));
        return node.ToJsonString();
    }

    [Fact]
    public async Task Fulfills_OtherSourceIncreaseOverDraft_Conflict()   // T-A11 觸發條件「其他來源合計增加」
    {
        var accepts = $$"""[ { "app": "{{P.Partner}}", "integration": "{{P.Integration}}" }, { "app": "{{P.Partner}}", "integration": "{{Integration2}}" } ]""";
        await SetupAsync(owner: P.OwnerPackage(accepts: accepts), partner: PartnerWithSecondSource($"[ {P.ConversionJson()} ]"));
        (await _admin.PutAsJsonAsync($"{Apps}/{P.Partner}/integrations/{Integration2}", new { enabled = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        var p = await PlanAsync(10);
        (await ConvertAsync(p, 10)).StatusCode.Should().Be(HttpStatusCode.Created);   // 草稿 10
        var f = await FieldsByLabel(_admin, P.Task);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{P.Task}/records", new
        {
            values = new Dictionary<string, object> { [f["no"]] = "T-2", [f["planLine2"]] = p.Line, [f["amount"]] = 1 }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());   // 佔量 11 > 10
        (await SavedAsync(p, "got") ?? 0).Should().Be(0);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK)]          // 5% 與 10% 都宣告 → 上限 11
    [InlineData(false, HttpStatusCode.Conflict)]   // 只有 5% 宣告 → 上限 10.5
    public async Task Fulfills_TwoConversions_MaxUsesLargestDeclaredPercent(bool tenDeclares, HttpStatusCode expected)   // T-A11 兩條轉換
    {
        var five = P.ConversionJson(tolerance: 5);
        var ten = P.ConversionJson(fulfills: tenDeclares ? $"{P.Owner}/plan-line.got" : null, tolerance: 10).Replace(P.Conversion, P.Conversion + "-b");
        await SetupAsync(partner: P.PartnerPackage(conversions: $"[ {five}, {ten} ]"));
        var p = await PlanAsync(10);
        // 兩條轉換共用同一份已轉量，5% 那條的超轉檢查會先擋住 > 10.5 的轉出；夾具先轉 10、再直接改庫成 11，過帳時只剩履約上限在檢查
        var converted = await _admin.PostAsJsonAsync($"{Base}/records/{p.Id}/conversions/{P.Conversion}-b/convert",
            new { lines = new[] { new { sourceLineId = p.Line, quantity = 10 } } });
        converted.StatusCode.Should().Be(HttpStatusCode.Created, await converted.Content.ReadAsStringAsync());
        var qtyKey = (await FieldsByLabel(_admin, P.HandLine))["qty"];
        Db(db =>
        {
            foreach (var r in db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(r => r.ValuesJson.Contains(qtyKey)).ToList())
                r.ValuesJson = r.ValuesJson.Replace($"\"{qtyKey}\":10", $"\"{qtyKey}\":11");
            return 0;
        });
        var res = await SetHandStatusAsync((await JsonOf(converted)).GetProperty("id").GetInt64(), "posted");
        res.StatusCode.Should().Be(expected, await res.Content.ReadAsStringAsync());
        (await SavedAsync(p, "got") ?? 0).Should().Be(expected == HttpStatusCode.OK ? 11 : 0);
    }

    // ---- T-A13(6)：升級預覽把有受保護資料時的旗標變更歸「會影響既有資料」----

    [Fact]
    public async Task Upgrade_ClearingLockFlagWithProtectedData_NotApplicable()   // T-A13(6)
    {
        await SetupAsync();
        var p = await PlanAsync(10);
        await HandAsync(p.Line, 4);
        (await SetPlanStatusAsync(p.Id, "done")).StatusCode.Should().Be(HttpStatusCode.OK);
        var newer = P.OwnerPackage(version: "1.1.0").Replace("\"readOnly\": true, \"locksDownstream\": true", "\"readOnly\": true");
        (await ImportAsync(newer)).StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await _admin.PostAsJsonAsync($"{Apps}/{P.Owner}/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var item = (await JsonOf(res)).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "state:plan.done");
        item.GetProperty("applicable").GetBoolean().Should().BeFalse(item.ToString());
        item.GetProperty("reason").GetString().Should().Be("stateLockProtected");
    }

    [Fact]
    public async Task Fulfills_PackageValidation()   // D-F1
    {
        (await RejectedAsync(P.PartnerPackage(conversions: $"[ {P.ConversionJson(fulfills: $"{P.Owner}/plan.no")} ]")))
            .Should().Contain("lines.fulfills");
        (await RejectedAsync(P.PartnerPackage(formatVersion: 14, conversions: $"[ {P.ConversionJson()} ]"))).Should().Contain("15");
    }

    [Fact]
    public async Task Fulfills_PartnerFieldWithoutTraceTotal_Blocked()   // D-F2
    {
        await SetupAsync(partner: P.PartnerPackage(conversions: $"[ {P.ConversionJson(fulfills: $"{P.Owner}/plan-line.qty")} ]"));
        Row().Status.Should().Be(IntegrationStatus.Blocked);
        Row().Reason.Should().Contain("不是可扣量的履約欄位");
    }
}
