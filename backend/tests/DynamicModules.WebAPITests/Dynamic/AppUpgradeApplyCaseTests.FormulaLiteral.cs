using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;

namespace DynamicModules.WebAPITests.Dynamic;

public partial class AppUpgradeApplyCaseTests
{
    /// <summary>
    /// hr0 複審 r3：新版同時新增欄位 tier 與公式欄位 flag。公式只在文字常值裡寫 "{tier}" 時不算引用，flag 不依賴 tier、可以單獨套用；
    /// 引號外的 {tier} 才是相依，只送 flag 會 400 缺少相依。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewFormula_BracesInsideTextLiterals_AreNotDependencies(bool quoted)
    {
        await OpenAsync();
        var expr = quoted ? "IF(\"{tier}\" = \"{tier}\", 1, 0)" : "{tier} * 2";
        await NewVersionAsync(p =>
        {
            FieldsOf(p, "customer").Add(Tier());
            FieldsOf(p, "customer").Add(JsonNode.Parse($$"""
                { "code": "flag", "type": "formula", "label": { "zh-TW": "旗標" }, "config": { "formula": {{JsonSerializer.Serialize(expr)}}, "resultType": "number", "scale": 0 } }
                """));
        });

        var preview = await PreviewAsync();
        var deps = Item(preview, "field:customer.flag").GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()).ToList();
        if (quoted) deps.Should().NotContain("field:customer.tier");
        else deps.Should().Contain("field:customer.tier");

        var res = await ApplyAsync(Token(preview), ["field:customer.flag"]);
        var body = await res.Content.ReadAsStringAsync();
        if (!quoted)
        {
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("field:customer.tier");
            return;
        }
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        Query((db, b) => FieldOf(db, b, "customer.flag").Config.Formula).Should().Be(expr, "字串裡的大括號原樣保留");
        Query((db, b) => b.Fields.ContainsKey("customer.tier")).Should().BeFalse("沒勾就不建");
    }
}
