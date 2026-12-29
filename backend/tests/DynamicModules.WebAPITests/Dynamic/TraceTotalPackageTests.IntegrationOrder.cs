using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTraceTotal;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>整合的調和順序（#518）：代號排在前面的整合追溯後面整合新增的欄位時，同一輪調和就要都裝好，不停在 Blocked。</summary>
public partial class TraceTotalPackageTests
{
    private const string EarlyCode = "aBasis";

    /// <summary>委託明細多一個唯讀明細追溯 basis（依據的委託明細）。</summary>
    private static string BasisOwner() => P.Swap(P.OwnerPackage(formatVersion: 34),
        """{ "code": "item", "type": "text", "label": { "zh-TW": "item" }, "config": { "required": true } },""",
        """
        { "code": "item", "type": "text", "label": { "zh-TW": "item" }, "config": { "required": true } },
        { "code": "basis", "type": "reference", "label": { "zh-TW": "basis" },
          "config": { "readOnly": true, "relation": "lineTrace", "refTarget": { "kind": "module", "key": "plan-line" } } },
        """);

    /// <summary>作業多一個整合 aBasis：task.basis 隨 fromPlan 加的 task.planLine 推得。</summary>
    private static string BasisPartner(string version = "1.0.0")
    {
        var root = JsonNode.Parse(P.PartnerPackage(version: version, formatVersion: 34))!;
        root["integrations"]!.AsArray().Add(JsonNode.Parse($$"""
            { "code": "{{EarlyCode}}", "name": { "zh-TW": "作業依據" },
              "with": [ { "id": "{{P.Owner}}", "modules": ["plan", "plan-line"] } ],
              "fields": [ { "module": "task", "block": "main", "code": "basis", "type": "reference", "label": { "zh-TW": "basis" },
                "config": { "readOnly": true, "relation": "lineTrace", "refTarget": { "kind": "module", "app": "{{P.Owner}}", "key": "plan-line" },
                            "derivedFrom": { "trace": "task.planLine", "field": "{{P.Owner}}/plan-line.basis" } } } ] }
            """));
        return root.ToJsonString();
    }

    [Fact]
    public async Task Reconcile_EarlierCodeTracesLaterIntegrationField_BothActiveInOnePass()
    {
        await ImportOkAsync(BasisOwner());
        await ImportOkAsync(BasisPartner());
        await OpenAsync(P.Partner);
        // 夥伴還沒開：兩個整合都啟用、等待中；開夥伴時同一輪一起安裝
        foreach (var code in new[] { EarlyCode, P.Integration })
        {
            var res = await _admin.PutAsJsonAsync($"{Apps}/{P.Partner}/integrations/{code}", new { enabled = true });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        }
        await OpenAsync(P.Owner);

        var rows = Db(db => db.Set<AppIntegration>().AsNoTracking().OrderBy(x => x.Code).ToList());
        rows.Should().HaveCount(2).And.OnlyContain(r => r.Status == IntegrationStatus.Active, string.Join("；", rows.Select(r => $"{r.Code}={r.Status} {r.Reason}")));
    }

    /// <summary>舊版作業：兩個整合都在，但 fromPlan 還沒有作業的追溯、aBasis 還沒有依據欄位（只有一個備註），兩者之間沒有相依。</summary>
    private static string BasisPartnerOld()
    {
        var root = JsonNode.Parse(P.PartnerPackage(formatVersion: 34, traceTotals: $$"""
            [ { "target": "{{P.Owner}}/plan-line.got", "module": "hand-line", "trace": "hand-line.planLine", "sum": "hand-line.qty", "states": ["posted"] } ]
            """))!;
        var fields = root["integrations"]![0]!["fields"]!.AsArray();
        foreach (var f in fields.Where(f => (string?)f!["module"] == "task").ToList()) fields.Remove(f);
        root["integrations"]!.AsArray().Add(JsonNode.Parse($$"""
            { "code": "{{EarlyCode}}", "name": { "zh-TW": "作業依據" },
              "with": [ { "id": "{{P.Owner}}", "modules": ["plan", "plan-line"] } ],
              "fields": [ { "module": "task", "block": "main", "code": "basisNote", "type": "text", "label": { "zh-TW": "basisNote" }, "config": {} } ] }
            """));
        return root.ToJsonString();
    }

    /// <summary>
    /// 升級（#518）：新版的 aBasis 追溯新版 fromPlan 才加的欄位。
    /// 已安裝（<paramref name="installed"/>）時欄位在套用整合項目那一步補上；啟用但還沒安裝時由最後的調和安裝。兩條路都要先做 fromPlan。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Upgrade_EarlierCodeTracesLaterIntegrationNewField_BothActive(bool installed)
    {
        await ImportOkAsync(BasisOwner());
        await ImportOkAsync(BasisPartnerOld());
        await OpenAsync(P.Owner);
        await OpenAsync(P.Partner);
        if (installed)
            foreach (var code in new[] { EarlyCode, P.Integration })
            {
                var on = await _admin.PutAsJsonAsync($"{Apps}/{P.Partner}/integrations/{code}", new { enabled = true });
                on.StatusCode.Should().Be(HttpStatusCode.OK, await on.Content.ReadAsStringAsync());
            }
        else
            // 啟用端點會當場安裝；直接寫資料庫造出「已啟用、還沒安裝」（同內建套件升級新增的整合：預設啟用）
            Db(db =>
            {
                foreach (var r in db.Set<AppIntegration>()) (r.Enabled, r.Status) = (true, IntegrationStatus.Waiting);
                return db.SaveChanges();
            });
        Db(db => db.Set<AppIntegration>().AsNoTracking().ToList()).Should().HaveCount(2).And.OnlyContain(r => r.Enabled && r.Installed == installed);

        var res = await UpgradePartnerRawAsync(BasisPartner("1.1.0"));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        var rows = Db(db => db.Set<AppIntegration>().AsNoTracking().OrderBy(x => x.Code).ToList());
        rows.Should().HaveCount(2).And.OnlyContain(r => r.Status == IntegrationStatus.Active, string.Join("；", rows.Select(r => $"{r.Code}={r.Status} {r.Reason}")));
        rows.Single(r => r.Code == EarlyCode).ItemsJson.Should().Contain("\"basis\"");
    }

    /// <summary>
    /// 只勾引用的一方（#548）：預覽要列出被引用的整合要一起勾，單獨送出以缺少相依擋下，不是套用到一半才回欄位不存在；
    /// 沒引用別人的那個整合可以單獨套用，套完後要等下一版才會再列出略過的那一方（同版號不能再更新），那時已經沒有相依、可以單獨補上。
    /// </summary>
    [Fact]
    public async Task Upgrade_IntegrationUsingAnothersNewField_ListsItAsDependency()
    {
        await ImportOkAsync(BasisOwner());
        await ImportOkAsync(BasisPartnerOld());
        await OpenAsync(P.Owner);
        await OpenAsync(P.Partner);
        foreach (var code in new[] { EarlyCode, P.Integration })
        {
            var on = await _admin.PutAsJsonAsync($"{Apps}/{P.Partner}/integrations/{code}", new { enabled = true });
            on.StatusCode.Should().Be(HttpStatusCode.OK, await on.Content.ReadAsStringAsync());
        }
        await ImportNewerAsync(BasisPartner("1.1.0"));

        const string early = $"integration:{EarlyCode}", later = $"integration:{P.Integration}";
        var preview = await PreviewPartnerAsync();
        DependsOn(preview, early).Should().Equal(later);
        DependsOn(preview, later).Should().BeEmpty();

        var alone = await UpgradeOnlyAsync(preview, early);
        alone.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await alone.Content.ReadAsStringAsync()).Should().Contain(later).And.NotContain("unbound");

        var first = await UpgradeOnlyAsync(preview, later);
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        await ImportNewerAsync(BasisPartner("1.2.0"));
        preview = await PreviewPartnerAsync();
        DependsOn(preview, early).Should().BeEmpty("被引用的欄位已經在了");
        var second = await UpgradeOnlyAsync(preview, early);
        second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
    }

    private const string EarlyId = $"integration:{EarlyCode}", LaterId = $"integration:{P.Integration}", SourceMissing = "integrationSourceMissing";

    /// <summary>
    /// 來源整合沒安裝（#552）：套用時它只換宣告、不建欄位，一起勾也會回 400，所以引用的一方先標不能勾、說明要先啟用哪個整合；
    /// 啟用來源（裝的是舊版，還沒有那個欄位）之後就能一起套。
    /// </summary>
    [Fact]
    public async Task Upgrade_SourceIntegrationNotInstalled_BlocksUntilEnabled()
    {
        await OpenBasisAsync(BasisPartnerOld(), EarlyCode);
        await ImportNewerAsync(BasisPartner("1.1.0"));

        var preview = await PreviewPartnerAsync();
        ReasonOf(preview, EarlyId).Should().Be((false, SourceMissing, "委託單履約"));
        ReasonOf(preview, LaterId).Applicable.Should().BeTrue();

        await EnableAsync(P.Integration);
        preview = await PreviewPartnerAsync();
        ReasonOf(preview, EarlyId).Applicable.Should().BeTrue();
        DependsOn(preview, EarlyId).Should().Equal(LaterId);
        await UpgradeOkAsync(preview, EarlyId, LaterId);
    }

    /// <summary>兩個整合都宣告同一個欄位（#552）：只要一個補得上就能勾，相依只列補得上的那個。</summary>
    [Fact]
    public async Task Upgrade_SeveralSources_DependsOnlyOnTheUsableOne()
    {
        await OpenBasisAsync(BasisPartnerOld(), EarlyCode, P.Integration);
        var root = JsonNode.Parse(BasisPartner("1.1.0"))!;
        var other = root["integrations"]![0]!.DeepClone();
        other["code"] = "aaOther";
        other["traceTotals"] = new JsonArray();
        foreach (var f in other["fields"]!.AsArray().Where(f => (string?)f!["module"] != "task").ToList()) other["fields"]!.AsArray().Remove(f);
        root["integrations"]!.AsArray().Add(other);
        await ImportNewerAsync(root.ToJsonString());

        var preview = await PreviewPartnerAsync();
        ReasonOf(preview, EarlyId).Applicable.Should().BeTrue();
        DependsOn(preview, EarlyId).Should().Equal(LaterId);
        await UpgradeOkAsync(preview, EarlyId, LaterId);
    }

    /// <summary>來源整合自己不能套用時，引用的一方跟著不能勾（#552）。</summary>
    [Fact]
    public async Task Upgrade_SourceIntegrationInConflict_BlocksTheBorrower()
    {
        await OpenBasisAsync(BasisPartnerOld(), EarlyCode, P.Integration);
        await ImportNewerAsync(BasisPartner("1.1.0"));
        var picked = RegisteredField(P.Integration, "hand-line", "planLine");
        Db(db => db.Set<Field>().Single(f => f.Id == picked).Type = FieldType.Text);

        var preview = await PreviewPartnerAsync();
        ReasonOf(preview, LaterId).Reason.Should().Be("integrationConflict");
        ReasonOf(preview, EarlyId).Should().Be((false, "dependsOnBlocked", LaterId));
    }

    /// <summary>來源整合這版沒改，但它的欄位已經被刪除（#552）：不能只看宣告就當成欄位還在。</summary>
    [Fact]
    public async Task Upgrade_SourceFieldDeleted_IsNotTreatedAsPresent()
    {
        var old = JsonNode.Parse(BasisPartner())!;
        var early = old["integrations"]!.AsArray().Single(d => (string?)d!["code"] == EarlyCode)!;
        early["fields"] = JsonNode.Parse("""[ { "module": "task", "block": "main", "code": "basisNote", "type": "text", "label": { "zh-TW": "basisNote" }, "config": {} } ]""");
        await OpenBasisAsync(old.ToJsonString(), EarlyCode, P.Integration);
        await ImportNewerAsync(BasisPartner("1.1.0"));
        ReasonOf(await PreviewPartnerAsync(), EarlyId).Applicable.Should().BeTrue("欄位還在");

        var picked = RegisteredField(P.Integration, "task", "planLine");
        Db(db => db.Set<Field>().Remove(db.Set<Field>().Single(f => f.Id == picked)));
        ReasonOf(await PreviewPartnerAsync(), EarlyId).Should().Be((false, SourceMissing, "委託單履約"));
    }

    /// <summary>上一版略過來源整合（#552）：宣告停在更早的版本，下一版照樣列出來源、一起勾就能套。</summary>
    [Fact]
    public async Task Upgrade_SourceSkippedLastTime_IsStillADependency()
    {
        await OpenBasisAsync(BasisPartnerOld(), EarlyCode, P.Integration);
        var middle = JsonNode.Parse(BasisPartner("1.1.0"))!;
        var oldEarly = JsonNode.Parse(BasisPartnerOld())!["integrations"]!.AsArray().Single(d => (string?)d!["code"] == EarlyCode)!.DeepClone();
        oldEarly["name"]!["zh-TW"] = "作業依據二";
        var list = middle["integrations"]!.AsArray();
        list.Remove(list.Single(d => (string?)d!["code"] == EarlyCode));
        list.Add(oldEarly);
        await ImportNewerAsync(middle.ToJsonString());
        await UpgradeOkAsync(await PreviewPartnerAsync(), EarlyId);

        await ImportNewerAsync(BasisPartner("1.2.0"));
        var preview = await PreviewPartnerAsync();
        DependsOn(preview, EarlyId).Should().Equal(LaterId);
        await UpgradeOkAsync(preview, EarlyId, LaterId);
    }

    /// <summary>兩個已安裝的整合這版互相引用對方的新欄位（#552）：套用時誰先都解析不到，預覽就要標不能勾。</summary>
    [Fact]
    public async Task Upgrade_IntegrationsBorrowingFromEachOther_AreBlocked()
    {
        await OpenBasisAsync(BasisPartnerOld(), EarlyCode, P.Integration);
        await ImportNewerAsync(MutualPartner());

        var preview = await PreviewPartnerAsync();
        var reasons = new[] { ReasonOf(preview, EarlyId), ReasonOf(preview, LaterId) };
        reasons.Should().OnlyContain(r => !r.Applicable);
        reasons.Select(r => r.Reason).Should().BeEquivalentTo([SourceMissing, "dependsOnBlocked"]);
    }

    /// <summary>兩個整合的宣告互相引用：aBasis 加 pick2、引用 fromPlan 的 planLine；fromPlan 加引用 pick2 的 basis2。</summary>
    private static string MutualPartner(bool earlyFirst = false)
    {
        var root = JsonNode.Parse(BasisPartner("1.1.0"))!;
        var early = root["integrations"]!.AsArray().Single(d => (string?)d!["code"] == EarlyCode)!;
        early["fields"]!.AsArray().Add(JsonNode.Parse($$"""
            { "module": "task", "block": "main", "code": "pick2", "type": "reference", "label": { "zh-TW": "pick2" },
              "config": { "relation": "lineTrace", "refTarget": { "kind": "module", "app": "{{P.Owner}}", "key": "plan-line" },
                          "linePick": { "headerGuard": { "field": "{{P.Owner}}/plan.status", "in": ["open"] } } } }
            """));
        root["integrations"]![0]!["fields"]!.AsArray().Add(JsonNode.Parse($$"""
            { "module": "task", "block": "main", "code": "basis2", "type": "reference", "label": { "zh-TW": "basis2" },
              "config": { "readOnly": true, "relation": "lineTrace", "refTarget": { "kind": "module", "app": "{{P.Owner}}", "key": "plan-line" },
                          "derivedFrom": { "trace": "task.pick2", "field": "{{P.Owner}}/plan-line.basis" } } }
            """));
        if (earlyFirst)
        {
            var list = root["integrations"]!.AsArray();
            list.Remove(early);
            list.Insert(0, early);
        }
        return root.ToJsonString();
    }

    /// <summary>
    /// 宣告互相引用、但 aBasis 引用的 planLine 早就在了（#552 審查 B1）：真正的相依只有一邊，不論宣告順序都要能一起套，
    /// 套用端照預覽的相依排，不能先套 fromPlan 而解析不到 pick2。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upgrade_MutualDeclarationsWithOneFieldAlreadyThere_ApplyInPreviewOrder(bool earlyFirst)
    {
        await OpenBasisAsync(BasisPartner(), P.Integration, EarlyCode);
        await ImportNewerAsync(MutualPartner(earlyFirst));

        var preview = await PreviewPartnerAsync();
        ReasonOf(preview, EarlyId).Applicable.Should().BeTrue();
        ReasonOf(preview, LaterId).Applicable.Should().BeTrue();
        DependsOn(preview, EarlyId).Should().BeEmpty("planLine 已經在了");
        DependsOn(preview, LaterId).Should().Equal(EarlyId);
        await UpgradeOkAsync(preview, EarlyId, LaterId);
    }

    /// <summary>
    /// 被引用的欄位改由另一個整合宣告（#552 審查 B2）：原本的整合套用時會取消登記，不能再當成欄位還在。
    /// 新來源已安裝 → 列成相依、一起勾能套；沒安裝 → 先標不能勾。原本的整合不能套用時欄位不會被取消登記，照舊沒有相依。
    /// </summary>
    [Theory]
    [InlineData("cSource", true)]
    [InlineData("zSource", true)]   // 代號排在原本的整合後面：引用的一方不能綁到原本登記的舊欄位
    [InlineData("cSource", false)]
    public async Task Upgrade_FieldMovedToAnotherIntegration_NeedsTheNewSource(string moved, bool installed)
    {
        var movedId = $"integration:{moved}";
        JsonObject Source(string field) => JsonNode.Parse($$"""
            { "code": "{{moved}}", "name": { "zh-TW": "新來源" }, "with": [ { "id": "{{P.Owner}}", "modules": ["plan", "plan-line"] } ], "fields": [ {{field}} ] }
            """)!.AsObject();
        var old = JsonNode.Parse(BasisPartner())!;
        // 作業的追溯和它推得的表頭（task.plan）一起搬
        var moving = string.Join(",", old["integrations"]![0]!["fields"]!.AsArray().Where(f => (string?)f!["module"] == "task").Select(f => f!.ToJsonString()));
        if (installed)
            old["integrations"]!.AsArray().Add(Source("""{ "module": "task", "block": "main", "code": "cNote", "type": "text", "label": { "zh-TW": "cNote" }, "config": {} }"""));
        await OpenBasisAsync(old.ToJsonString(), installed ? [P.Integration, EarlyCode, moved] : [P.Integration, EarlyCode]);

        // 新版：fromPlan 不再有作業的追溯（同舊版作業的寫法），改由 cSource 宣告；aBasis 只改名稱
        var next = JsonNode.Parse(BasisPartnerOld())!;
        next["manifest"]!["version"] = "1.1.0";
        var list = next["integrations"]!.AsArray();
        list.Remove(list.Single(d => (string?)d!["code"] == EarlyCode));
        var early = JsonNode.Parse(BasisPartner())!["integrations"]!.AsArray().Single(d => (string?)d!["code"] == EarlyCode)!.DeepClone();
        early["name"]!["zh-TW"] = "作業依據二";
        list.Add(early);
        list.Add(Source(moving));
        await ImportNewerAsync(next.ToJsonString());

        var preview = await PreviewPartnerAsync();
        ReasonOf(preview, LaterId).Applicable.Should().BeTrue();
        if (installed)
        {
            ReasonOf(preview, EarlyId).Applicable.Should().BeTrue();
            DependsOn(preview, EarlyId).Should().Equal(movedId);
            await UpgradeOkAsync(preview, EarlyId, LaterId, movedId);
            var basis = RegisteredField(EarlyCode, "task", "basis");
            Db(db => db.Set<Field>().AsNoTracking().Single(f => f.Id == basis)).Config.DerivedFrom!.TraceFieldId
                .Should().Be(RegisteredField(moved, "task", "planLine"), "要跟著新來源的欄位推得，不是取消登記的那個");
            return;
        }
        ReasonOf(preview, EarlyId).Should().Be((false, SourceMissing, "新來源"));

        var picked = RegisteredField(P.Integration, "hand-line", "planLine");
        Db(db => db.Set<Field>().Single(f => f.Id == picked).Type = FieldType.Text);
        preview = await PreviewPartnerAsync();
        ReasonOf(preview, LaterId).Reason.Should().Be("integrationConflict");
        ReasonOf(preview, EarlyId).Applicable.Should().BeTrue("fromPlan 不套，欄位照舊登記著");
    }

    /// <summary>引用的一方沒安裝過、來源不能套用（#552 審查 B3）：它只換宣告、單獨套用會成功，不連帶擋下。</summary>
    [Fact]
    public async Task Upgrade_BorrowerNotInstalled_IsNotBlockedByAConflictedSource()
    {
        await OpenBasisAsync(BasisPartnerOld(), P.Integration);
        await ImportNewerAsync(BasisPartner("1.1.0"));
        DependsOn(await PreviewPartnerAsync(), EarlyId).Should().Equal([LaterId], "來源能套用時一起換");
        var picked = RegisteredField(P.Integration, "hand-line", "planLine");
        Db(db => db.Set<Field>().Single(f => f.Id == picked).Type = FieldType.Text);

        var preview = await PreviewPartnerAsync();
        ReasonOf(preview, LaterId).Reason.Should().Be("integrationConflict");
        ReasonOf(preview, EarlyId).Applicable.Should().BeTrue();
        DependsOn(preview, EarlyId).Should().BeEmpty();
        var alone = await UpgradeOnlyAsync(preview, EarlyId);
        alone.StatusCode.Should().Be(HttpStatusCode.OK, await alone.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// #557：欄位改由另一個整合宣告、引用它的整合這版沒改（不列進升級項目）。套用後引用的一方要跟著接到新欄位，
    /// 不能停在取消登記的舊欄位；客戶在自己欄位上改的標籤不能被蓋掉。新來源的代號排在原整合前、後各一例。
    /// </summary>
    [Theory]
    [InlineData("cSource")]
    [InlineData("zSource")]
    public async Task Upgrade_FieldMoved_UnchangedReferrerFollowsTheNewField_557(string moved)
    {
        await OpenMovableAsync(moved);
        var basis = RegisteredField(EarlyCode, "task", "basis");
        Db(db => db.Set<Field>().Single(f => f.Id == basis).LabelI18n = new I18nText([KeyValuePair.Create("zh-TW", "客戶改的依據")]));
        await ImportNewerAsync(MovedPartner(moved, renameReferrer: false));

        var preview = await PreviewPartnerAsync();
        preview.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).Should().NotContain(EarlyId);
        await UpgradeOkAsync(preview, LaterId, $"integration:{moved}");

        var field = Db(db => db.Set<Field>().AsNoTracking().Single(f => f.Id == basis));
        field.Config.DerivedFrom!.TraceFieldId.Should().Be(RegisteredField(moved, "task", "planLine"));
        field.LabelI18n.Resolve("zh-TW").Should().Be("客戶改的依據");
    }

    /// <summary>
    /// #557 第二種情況：只勾新來源和引用的一方、不勾原本的整合，舊欄位沒取消登記、新舊登記並存。
    /// 引用的一方要接到預覽列為相依的新來源，不看整合代號排序。
    /// </summary>
    [Theory]
    [InlineData("cSource")]
    [InlineData("zSource")]
    public async Task Upgrade_FieldMoved_OriginalNotSelected_ReferrerUsesTheNewSource_557(string moved)
    {
        await OpenMovableAsync(moved);
        await ImportNewerAsync(MovedPartner(moved, renameReferrer: true));

        var preview = await PreviewPartnerAsync();
        DependsOn(preview, EarlyId).Should().Equal($"integration:{moved}");
        await UpgradeOkAsync(preview, EarlyId, $"integration:{moved}");

        var basis = RegisteredField(EarlyCode, "task", "basis");
        Db(db => db.Set<Field>().AsNoTracking().Single(f => f.Id == basis)).Config.DerivedFrom!.TraceFieldId
            .Should().Be(RegisteredField(moved, "task", "planLine"));
    }

    /// <summary>
    /// #557：引用的一方是另一個積木包的整合（它的自動事件讀夥伴整合加的欄位）。欄位換整合宣告後，
    /// 事件要跟著改讀新欄位、整合維持運作，不能停在舊欄位而在調和時判定定義不同。
    /// </summary>
    [Fact]
    public async Task Upgrade_FieldMoved_ReferrerInAnotherAppFollows_557()
    {
        const string watch = "ttWatch", post = "tt-watch-post";
        const string extra = """{ "module": "hand", "block": "main", "code": "extra", "type": "text", "label": { "zh-TW": "extra" }, "config": {} }""";
        static string Note(string code) => $$"""{ "module": "task", "block": "main", "code": "{{code}}", "type": "text", "label": { "zh-TW": "{{code}}" }, "config": {} }""";
        static string Partner(string version, string c, string d)
        {
            var root = JsonNode.Parse(BasisPartner(version))!;
            root["integrations"]!.AsArray().Add(SourceOf("cSource", c));
            root["integrations"]!.AsArray().Add(SourceOf("dSource", d));
            return root.ToJsonString();
        }
        var owner = JsonNode.Parse(BasisOwner())!;
        owner["integrations"] = JsonNode.Parse($$"""
            [ { "code": "{{watch}}", "name": { "zh-TW": "交付後建委託" }, "with": [ { "id": "{{P.Partner}}", "modules": ["hand"] } ], "fields": [],
                "events": [ { "code": "{{post}}", "name": { "zh-TW": "交付建委託" }, "active": true, "source": "{{P.Partner}}/hand",
                  "trigger": { "on": "transition", "from": ["draft"], "to": "posted" }, "when": null,
                  "effects": [ { "code": "make", "kind": "create", "target": "plan",
                    "set": [ { "to": "plan.no", "from": { "side": "header", "field": "{{P.Partner}}/hand.extra" } } ] } ] } ] } ]
            """);
        await ImportOkAsync(owner.ToJsonString());
        await ImportOkAsync(Partner("1.0.0", $"{extra}, {Note("cNote")}", Note("dNote")));
        await OpenAsync(P.Owner);
        await OpenAsync(P.Partner);
        foreach (var code in new[] { "cSource", "dSource" }) await EnableAsync(code);
        var on = await _admin.PutAsJsonAsync($"{Apps}/{P.Owner}/integrations/{watch}", new { enabled = true });
        on.StatusCode.Should().Be(HttpStatusCode.OK, await on.Content.ReadAsStringAsync());
        string Definition() => Db(db => JsonSerializer.Serialize(db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == post).Definition));
        var oldField = RegisteredField("cSource", "hand", "extra");
        Definition().Should().Contain($"\"FieldId\":{oldField}}}");

        await ImportNewerAsync(Partner("1.1.0", Note("cNote"), $"{extra}, {Note("dNote")}"));
        await UpgradeOkAsync(await PreviewPartnerAsync(), "integration:cSource", "integration:dSource");

        var newField = RegisteredField("dSource", "hand", "extra");
        newField.Should().NotBe(oldField);
        Definition().Should().Contain($"\"FieldId\":{newField}}}").And.NotContain($"\"FieldId\":{oldField}}}");
        Db(db => db.Set<AppIntegration>().AsNoTracking().Single(r => r.Code == watch)).Status.Should().Be(IntegrationStatus.Active);
    }

    private static JsonNode SourceOf(string code, string fields) => JsonNode.Parse($$"""
        { "code": "{{code}}", "name": { "zh-TW": "新來源" }, "with": [ { "id": "{{P.Owner}}", "modules": ["plan", "plan-line"] } ], "fields": [ {{fields}} ] }
        """)!;

    /// <summary>作業追溯由 fromPlan 宣告、aBasis 引用；<paramref name="moved"/> 是一起裝好、只有備註欄位的第三個整合。</summary>
    private async Task OpenMovableAsync(string moved)
    {
        var old = JsonNode.Parse(BasisPartner())!;
        old["integrations"]!.AsArray().Add(SourceOf(moved, """{ "module": "task", "block": "main", "code": "cNote", "type": "text", "label": { "zh-TW": "cNote" }, "config": {} }"""));
        await OpenBasisAsync(old.ToJsonString(), P.Integration, EarlyCode, moved);
    }

    /// <summary>新版：作業的追溯改由 <paramref name="moved"/> 宣告；aBasis 宣告照舊，<paramref name="renameReferrer"/> 時只改名稱讓它列出來。</summary>
    private static string MovedPartner(string moved, bool renameReferrer)
    {
        var moving = string.Join(",", JsonNode.Parse(BasisPartner())!["integrations"]![0]!["fields"]!.AsArray()
            .Where(f => (string?)f!["module"] == "task").Select(f => f!.ToJsonString()));
        var next = JsonNode.Parse(BasisPartnerOld())!;
        next["manifest"]!["version"] = "1.1.0";
        var list = next["integrations"]!.AsArray();
        list.Remove(list.Single(d => (string?)d!["code"] == EarlyCode));
        var early = JsonNode.Parse(BasisPartner())!["integrations"]!.AsArray().Single(d => (string?)d!["code"] == EarlyCode)!.DeepClone();
        if (renameReferrer) early["name"]!["zh-TW"] = "作業依據二";
        list.Add(early);
        list.Add(SourceOf(moved, moving));
        return next.ToJsonString();
    }

    /// <summary>開委託單與作業，啟用（當場安裝）指定的整合。</summary>
    private async Task OpenBasisAsync(string partner, params string[] enabled)
    {
        await ImportOkAsync(BasisOwner());
        await ImportOkAsync(partner);
        await OpenAsync(P.Owner);
        await OpenAsync(P.Partner);
        foreach (var code in enabled) await EnableAsync(code);
    }

    private async Task EnableAsync(string code)
    {
        var on = await _admin.PutAsJsonAsync($"{Apps}/{P.Partner}/integrations/{code}", new { enabled = true });
        on.StatusCode.Should().Be(HttpStatusCode.OK, await on.Content.ReadAsStringAsync());
        Db(db => db.Set<AppIntegration>().AsNoTracking().Single(r => r.Code == code)).Status.Should().Be(IntegrationStatus.Active);
    }

    private long RegisteredField(string integration, string module, string code) =>
        IntegrationItems.Parse(Db(db => db.Set<AppIntegration>().AsNoTracking().Single(r => r.Code == integration)).ItemsJson)
            .Fields.Single(f => f.Module == module && f.Code == code).FieldId;

    private static (bool Applicable, string? Reason, string? Detail) ReasonOf(JsonElement preview, string id)
    {
        var item = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);
        string? Text(string name) => item.TryGetProperty(name, out var v) ? v.GetString() : null;
        return (item.GetProperty("applicable").GetBoolean(), Text("reason"), Text("detail"));
    }

    private async Task UpgradeOkAsync(JsonElement preview, params string[] ids)
    {
        var res = await _admin.PostAsJsonAsync($"{Apps}/{P.Partner}/upgrade", new { token = preview.GetProperty("token").GetString(), items = ids });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        Db(db => db.Set<AppIntegration>().AsNoTracking().ToList()).Where(r => r.Installed).Should().OnlyContain(r => r.Status == IntegrationStatus.Active);
    }

    /// <summary>匯入已開啟應用程式的新版本：更新既有的積木包，回 200 不是 201。</summary>
    private async Task ImportNewerAsync(string json)
    {
        var res = await ImportAsync(json);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> PreviewPartnerAsync() =>
        await JsonOf(await _admin.PostAsJsonAsync($"{Apps}/{P.Partner}/upgrade/preview", new { }));

    private static List<string?> DependsOn(JsonElement preview, string id) =>
        preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id)
            .GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()).ToList();

    private Task<HttpResponseMessage> UpgradeOnlyAsync(JsonElement preview, string id) =>
        _admin.PostAsJsonAsync($"{Apps}/{P.Partner}/upgrade", new { token = preview.GetProperty("token").GetString(), items = new[] { id } });
}
