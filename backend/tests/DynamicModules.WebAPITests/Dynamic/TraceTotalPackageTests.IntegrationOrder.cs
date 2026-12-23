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
        await ImportNewerAsync(root.ToJsonString());

        var preview = await PreviewPartnerAsync();
        var reasons = new[] { ReasonOf(preview, EarlyId), ReasonOf(preview, LaterId) };
        reasons.Should().OnlyContain(r => !r.Applicable);
        reasons.Select(r => r.Reason).Should().BeEquivalentTo([SourceMissing, "dependsOnBlocked"]);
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
