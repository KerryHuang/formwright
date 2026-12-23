using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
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
    private static string BasisPartner()
    {
        var root = JsonNode.Parse(P.PartnerPackage(formatVersion: 34))!;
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
}
