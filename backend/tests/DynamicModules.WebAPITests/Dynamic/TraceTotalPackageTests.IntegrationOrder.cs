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
