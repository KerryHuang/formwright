using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTraceTotal;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #557 的改接規則：引用的欄位解析到別的 Id 就一定跟著調和；只換客戶沒改過的設定；改接失敗只擋那一個整合，不讓升級失敗。
/// 欄位 extra 都從 cSource 搬到 dSource，引用的一方這版沒改、不會列在預覽。
/// </summary>
public partial class TraceTotalPackageTests
{
    private const string Watch = "ttWatch", WatchPost = "tt-watch-post", Referrer = "eRef";

    private static string FieldJson(string module, string code, string type, string config = "{}") =>
        $$"""{ "module": "{{module}}", "block": "main", "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}} }""";

    /// <summary>把 cSource、dSource 兩個整合加進積木包；<paramref name="field"/> 由 cSource（<paramref name="moved"/> 時 dSource）宣告，兩個整合各有一個不動的備註。</summary>
    private static string WithSources(string package, string partner, string partnerModule, string field, string noteModule, bool moved, params string[] others)
    {
        var root = JsonNode.Parse(package)!;
        if (root["integrations"] is null) root["integrations"] = new JsonArray();
        JsonNode Source(string code, bool has) => JsonNode.Parse($$"""
            { "code": "{{code}}", "name": { "zh-TW": "{{code}}" }, "with": [ { "id": "{{partner}}", "modules": ["{{partnerModule}}"] } ],
              "fields": [ {{(has ? field + ", " : "")}}{{FieldJson(noteModule, code + "Note", "text")}} ] }
            """)!;
        foreach (var node in new[] { Source("cSource", !moved), Source("dSource", moved) }.Concat(others.Select(o => JsonNode.Parse(o)!)))
            root["integrations"]!.AsArray().Add(node);
        return root.ToJsonString();
    }

    private async Task EnableInAsync(string app, params string[] codes)
    {
        foreach (var code in codes)
        {
            var on = await _admin.PutAsJsonAsync($"{Apps}/{app}/integrations/{code}", new { enabled = true });
            on.StatusCode.Should().Be(HttpStatusCode.OK, await on.Content.ReadAsStringAsync());
            var row = IntegrationRow(code);
            row.Status.Should().Be(IntegrationStatus.Active, row.Reason);
        }
    }

    private AppIntegration IntegrationRow(string code) => Db(db => db.Set<AppIntegration>().AsNoTracking().Single(r => r.Code == code));

    private Field FieldRow(long id) => Db(db => db.Set<Field>().AsNoTracking().Single(f => f.Id == id));

    private static async Task<List<string>> WarningsAsync(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();
    }

    // ---- 只有轉換、只有履約來源引用（必修 2）----

    /// <summary>擁有者的欄位由它自己的兩個整合之一加上；來源積木包的 fromPlan 用 <paramref name="partner"/> 引用它。</summary>
    private async Task OpenOwnerSourcesAsync(string field, string partner)
    {
        await ImportOkAsync(WithSources(P.OwnerPackage(formatVersion: 34), P.Partner, "hand", field, "plan", moved: false));
        await ImportOkAsync(partner);
        await OpenAsync(P.Owner);
        await OpenAsync(P.Partner);
        foreach (var m in new[] { P.Plan, P.PlanLine, P.Hand, P.HandLine, P.Task }) Grant(m);
        await EnableInAsync(P.Owner, "cSource", "dSource");
        await EnableInAsync(P.Partner, P.Integration);
    }

    private async Task<HttpResponseMessage> MoveOwnerFieldAsync(string field) =>
        (await UpgradeAppAsync(P.Owner, WithSources(P.OwnerPackage(version: "1.1.0", formatVersion: 34), P.Partner, "hand", field, "plan", moved: true))).Res;

    /// <summary>轉換不改接（已轉過的單據照舊定義算），但一定要調和：判成定義不同、標 Blocked 並警告，不能默默留在舊欄位。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_UsedOnlyByConversion_IsReconciledAndWarned_557()
    {
        var memo = FieldJson("plan", "memo", "text");
        await OpenOwnerSourcesAsync(memo, P.PartnerPackage(formatVersion: 34,
            conversions: $"[ {P.Swap(P.ConversionJson(), $"{P.Owner}/plan.no", $"{P.Owner}/plan.memo")} ]"));

        var warnings = await WarningsAsync(await MoveOwnerFieldAsync(memo));

        warnings.Should().ContainSingle(w => w.Contains("委託單履約") && w.Contains(P.Conversion));
        IntegrationRow(P.Integration).Status.Should().Be(IntegrationStatus.Blocked);
    }

    /// <summary>履約來源要接到新的履約欄位並重算，整合照常運作。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_UsedOnlyByTraceTotal_FollowsAndRecomputes_557()
    {
        var total = FieldJson("plan-line", "tt", "decimal",
            $$"""{ "scale": 3, "readOnly": true, "traceTotal": { "manual": "none", "accepts": [ { "app": "{{P.Partner}}", "integration": "{{P.Integration}}" } ] } }""");
        await OpenOwnerSourcesAsync(total, P.PartnerPackage(formatVersion: 34, traceTotals: $$"""
            [ { "target": "{{P.Owner}}/plan-line.tt", "module": "task", "trace": "task.planLine", "sum": "task.amount" } ]
            """));
        var plan = await PlanAsync();
        await TaskAsync(plan.Line, 2);
        var old = RegisteredField("cSource", "plan-line", "tt");
        Db(db => db.Set<TraceTotalSource>().Single(s => s.IntegrationCode == P.Integration)).TargetFieldId.Should().Be(old);

        var warnings = await WarningsAsync(await MoveOwnerFieldAsync(total));

        warnings.Should().NotContain(w => w.Contains("委託單履約"));
        var now = RegisteredField("dSource", "plan-line", "tt");
        now.Should().NotBe(old);
        Db(db => db.Set<TraceTotalSource>().Single(s => s.IntegrationCode == P.Integration)).TargetFieldId.Should().Be(now);
        IntegrationRow(P.Integration).Status.Should().Be(IntegrationStatus.Active);
        var values = JsonDocument.Parse(Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Single(r => r.Id == plan.Line).ValuesJson)).RootElement;
        values.GetProperty($"f_{now}").GetDecimal().Should().Be(2);
    }

    // ---- 公式引用（必修 3、建議 4、10）----

    /// <summary>eRef 在交付單上的兩個公式都讀 extra。</summary>
    private static string FormulaPartner(bool moved, string version = "1.0.0", string onPartnerClosed = "skip") => WithSources(
        P.PartnerPackage(version: version, formatVersion: 34), P.Owner, "plan", FieldJson("hand", "extra", "decimal", """{ "scale": 3 }"""), "hand", moved,
        $$"""
        { "code": "{{Referrer}}", "name": { "zh-TW": "公式引用方" }, "onPartnerClosed": "{{onPartnerClosed}}", "with": [ { "id": "{{P.Owner}}", "modules": ["plan"] } ],
          "fields": [ {{FieldJson("hand", "twice", "formula", """{ "formula": "{extra} * 2", "resultType": "number", "scale": 3 }""")}},
                      {{FieldJson("hand", "thrice", "formula", """{ "formula": "{extra} * 3", "resultType": "number", "scale": 3 }""")}} ] }
        """);

    /// <summary>裝好並存一張 extra = 5 的交付單；回單據 Id。</summary>
    private async Task<long> OpenFormulaAsync(bool installNewSource = true, string onPartnerClosed = "skip")
    {
        await ImportOkAsync(P.OwnerPackage());
        await ImportOkAsync(FormulaPartner(moved: false, onPartnerClosed: onPartnerClosed));
        await OpenAsync(P.Owner);
        await OpenAsync(P.Partner);
        Grant(P.Hand);
        await EnableInAsync(P.Partner, installNewSource ? ["cSource", "dSource", Referrer] : ["cSource", Referrer]);
        var f = await FieldsByLabel(_admin, P.Hand);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{P.Hand}/records", new { values = new Dictionary<string, object> { [f["no"]] = "H-1", [f["extra"]] = 5 } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private string Formula(string code) => FieldRow(RegisteredField(Referrer, "hand", code)).Config.Formula!;

    private (string Values, string RowVersion) RecordRow(long id) => Db(db =>
    {
        var r = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Single(x => x.Id == id);
        return (r.ValuesJson, r.RowVersion);
    });

    /// <summary>
    /// 客戶改過的公式保留現值，升級結果寫明哪個整合的哪個欄位要自己檢查；同一個整合沒改過的公式照樣換。
    /// 兩個都改過就沒有東西要換：不送更新、整個模組不重算，記錄原封不動。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upgrade_FieldMoved_CustomizedFormulaIsKeptAndWarned_557(bool both)
    {
        var hand = await OpenFormulaAsync();
        var mine = $"{{{RegisteredField("cSource", "hand", "extra")}}} * 20";
        var customized = both ? new[] { "twice", "thrice" } : ["twice"];
        // 直接改資料庫、不重算：保存值仍是舊公式算的，升級若重算就看得出來
        foreach (var code in customized)
        {
            var id = RegisteredField(Referrer, "hand", code);
            Db(db => { var f = db.Set<Field>().Single(x => x.Id == id); f.Config = f.Config with { Formula = mine }; return 0; });
        }
        var before = RecordRow(hand);

        var warnings = await WarningsAsync((await UpgradeAppAsync(P.Partner, FormulaPartner(moved: true, "1.1.0"))).Res);

        foreach (var code in customized)
        {
            Formula(code).Should().Be(mine);
            warnings.Should().ContainSingle(w => w.Contains("公式引用方") && w.Contains(code));
        }
        warnings.Should().HaveCount(customized.Length);
        if (both) RecordRow(hand).Should().Be(before, "沒有公式要換就不重算");
        else Formula("thrice").Should().Be($"{{{RegisteredField("dSource", "hand", "extra")}}} * 3");
        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Active);
    }

    /// <summary>新來源到最後調和才安裝（內建預設啟用）：引用方也要接到它建出來的欄位。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_NewSourceInstalledWhileReconciling_ReferrerFollows_557()
    {
        await OpenFormulaAsync(installNewSource: false);
        Db(db => { var r = db.Set<AppIntegration>().Single(x => x.Code == "dSource"); (r.Enabled, r.Status) = (true, IntegrationStatus.Waiting); return 0; });

        await WarningsAsync((await UpgradeAppAsync(P.Partner, FormulaPartner(moved: true, "1.1.0"))).Res);

        Formula("twice").Should().Be($"{{{RegisteredField("dSource", "hand", "extra")}}} * 2");
        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Active);
    }

    /// <summary>
    /// 沒列在預覽的引用方改接失敗：升級照樣成功，只有它標 Blocked 並警告；同一個整合前面已換好的欄位與重算值一起還原，不留寫一半的資料。
    /// </summary>
    [Fact]
    public async Task Upgrade_FieldMoved_RewireFails_OnlyThatIntegrationIsBlocked_NothingHalfWritten_557()
    {
        var hand = await OpenFormulaAsync();
        var (twice, thrice) = (Formula("twice"), Formula("thrice"));
        var before = RecordRow(hand);
        // 夾具：第二個公式欄位被履約來源當合計用，改公式會被設計器規則擋下；第一個欄位那時已經換好
        var locked = RegisteredField(Referrer, "hand", "thrice");
        Db(db =>
        {
            db.Set<TraceTotalSource>().Add(new TraceTotalSource
            {
                TargetFieldId = locked, TargetModuleId = 0, AppId = db.Set<App>().Single(a => a.Key == P.Owner).Id, IntegrationCode = "fixture",
                SourceModuleId = 0, TraceFieldId = locked, SumFieldId = locked, StatesMode = TraceTotalSource.NonCancelled, States = [], StateModuleId = 0
            });
            return 0;
        });

        var warnings = await WarningsAsync((await UpgradeAppAsync(P.Partner, FormulaPartner(moved: true, "1.1.0"))).Res);

        warnings.Should().ContainSingle(w => w.Contains("公式引用方"));
        Db(db => db.Set<App>().Single(x => x.Key == P.Partner).PackageVersion).Should().Be("1.1.0");
        var row = IntegrationRow(Referrer);
        row.Status.Should().Be(IntegrationStatus.Blocked);
        row.Reason.Should().Contain("thrice");
        (Formula("twice"), Formula("thrice")).Should().Be((twice, thrice));
        RecordRow(hand).Should().Be(before);
        IntegrationRow("dSource").Status.Should().Be(IntegrationStatus.Active);
    }

    /// <summary>已經接好之後再升一版（宣告都沒變）、或關閉再重開：接線、記錄與狀態都不變，也沒有警告。</summary>
    [Fact]
    public async Task Upgrade_AfterRewire_SameDeclarationsAgain_ChangesNothing_557()
    {
        var hand = await OpenFormulaAsync();
        await WarningsAsync((await UpgradeAppAsync(P.Partner, FormulaPartner(moved: true, "1.1.0"))).Res);
        var before = (Formula("twice"), Formula("thrice"), RecordRow(hand), IntegrationRow(Referrer).ItemsJson, IntegrationRow(Referrer).Status);

        (await WarningsAsync((await UpgradeAppAsync(P.Partner, FormulaPartner(moved: true, "1.2.0"))).Res)).Should().BeEmpty();
        (Formula("twice"), Formula("thrice"), RecordRow(hand), IntegrationRow(Referrer).ItemsJson, IntegrationRow(Referrer).Status).Should().Be(before);

        await CloseAsync(P.Partner);
        (await ReopenAsync(P.Partner)).StatusCode.Should().Be(HttpStatusCode.OK);
        (Formula("twice"), Formula("thrice"), RecordRow(hand), IntegrationRow(Referrer).Status).Should().Be((before.Item1, before.Item2, before.Item3, IntegrationStatus.Active));
    }

    // ---- 事件引用（建議 10）、別的應用程式登記損壞（建議 5）----

    private static string WatchedPartner(string version, bool moved) =>
        WithSources(BasisPartner(version), P.Owner, "plan", FieldJson("hand", "extra", "text"), "task", moved);

    /// <summary>委託方（另一個積木包）的整合 ttWatch：交付後建委託，單號讀交付單上由 cSource 加的 extra。</summary>
    private async Task OpenWatchAsync(string onPartnerClosed = "skip")
    {
        var owner = JsonNode.Parse(BasisOwner())!;
        owner["integrations"] = JsonNode.Parse($$"""
            [ { "code": "{{Watch}}", "name": { "zh-TW": "交付後建委託" }, "onPartnerClosed": "{{onPartnerClosed}}", "with": [ { "id": "{{P.Partner}}", "modules": ["hand"] } ], "fields": [],
                "events": [ { "code": "{{WatchPost}}", "name": { "zh-TW": "交付建委託" }, "active": true, "source": "{{P.Partner}}/hand",
                  "trigger": { "on": "transition", "from": ["draft"], "to": "posted" }, "when": null,
                  "effects": [ { "code": "make", "kind": "create", "target": "plan",
                    "set": [ { "to": "plan.no", "from": { "side": "header", "field": "{{P.Partner}}/hand.extra" } } ] } ] } ] } ]
            """);
        await ImportOkAsync(owner.ToJsonString());
        await ImportOkAsync(WatchedPartner("1.0.0", moved: false));
        await OpenAsync(P.Owner);
        await OpenAsync(P.Partner);
        await EnableInAsync(P.Partner, "cSource", "dSource");
        await EnableInAsync(P.Owner, Watch);
    }

    private ModuleEvent WatchEvent() => Db(db => db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == WatchPost));

    /// <summary>客戶改過的事件不改：定義原封不動，由調和判成定義不同、標 Blocked 並警告，升級照樣成功。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_CustomizedEventIsKept_AndWarned_557()
    {
        await OpenWatchAsync();
        Db(db =>
        {
            var e = db.Set<ModuleEvent>().Single(x => x.Key == WatchPost);
            e.Definition = e.Definition with { Effects = [.. e.Definition.Effects.Select(fx => fx with { Code = "mine" })] };
            return 0;
        });
        var mine = JsonSerializer.Serialize(WatchEvent().Definition);

        var warnings = await WarningsAsync((await UpgradeAppAsync(P.Partner, WatchedPartner("1.1.0", moved: true))).Res);

        JsonSerializer.Serialize(WatchEvent().Definition).Should().Be(mine);
        warnings.Should().ContainSingle(w => w.Contains("交付後建委託") && w.Contains(WatchPost));
        IntegrationRow(Watch).Status.Should().Be(IntegrationStatus.Blocked);
    }

    /// <summary>別的應用程式有一筆損壞的登記：跳過它並警告，升級照樣成功，事件不動。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_OtherAppsRegistrationCorrupted_SkippedAndWarned_557()
    {
        await OpenWatchAsync();
        await ImportNewerAsync(WatchedPartner("1.1.0", moved: true));
        Db(db => { db.Set<AppIntegration>().Single(x => x.Code == Watch).ItemsJson = "{"; return 0; });
        var preview = await PreviewPartnerAsync();
        preview.GetRawText().Should().NotContain(WatchPost, "別的積木包掛在這裡的事件不算這份套件的");
        var definition = JsonSerializer.Serialize(WatchEvent().Definition);

        var res = await _admin.PostAsJsonAsync($"{Apps}/{P.Partner}/upgrade",
            new { token = preview.GetProperty("token").GetString(), items = new[] { "integration:cSource", "integration:dSource" } });

        (await WarningsAsync(res)).Should().ContainSingle(w => w.Contains("交付後建委託"));
        JsonSerializer.Serialize(WatchEvent().Definition).Should().Be(definition);
        IntegrationRow(Watch).ItemsJson.Should().Be("{");
    }
}
