using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 套件格式 35（s3c5，s3c 設計 §7.6、§9）：報表分組與欄分組的帳齡分段（bucket age、ageBreaks，K-06）、headerTrace 欄位的 linePick／derive（K-07 表頭模式）。
/// 34 以下整份拒絕（AppJson、驗證器、schema 同案）。執行由 WebAPITests 的 AccountingSalesInvoiceTests.Receipt（會計用途）、
/// HeaderPickTests 與 ReportWindowStatementTests（測試套件與報表的第二用途）證明。
/// </summary>
public class AppFormat35Tests
{
    private static readonly JsonSchema Evaluator = JsonSchema.FromText(File.ReadAllText(Path.Combine(FindApps(), "app.schema.json")));

    private static string FindApps()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) return Path.Combine(dir.FullName, "apps");
        throw new FileNotFoundException("找不到 apps/app.schema.json");
    }

    private static List<string> Errors(JsonNode p)
    {
        var parsed = AppJson.Parse(p.ToJsonString());
        if (parsed.Errors.Count > 0) return parsed.Errors.ToList();
        return AppPackageValidator.Validate(parsed.V2!).Errors.ToList();
    }

    private static JsonNode Accounting() => JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), "accounting.app.json")))!;

    private static JsonObject AgingColumnGroup(JsonNode p) =>
        p["reports"]!.AsArray().OfType<JsonObject>().Single(r => (string)r["code"]! == "accArAging")["definition"]!["layout"]!["columnGroup"]!.AsObject();

    /// <summary>
    /// 自動轉移驗證第 3 條（s3c5 放寬）：發票是整合履約來源（出貨、訂單的已開票量）的狀態判斷模組，已開立 → 已結清的自動轉移
    /// 只在兩端對來源都算時允許；來源只算已開立（切換會改變累計）就照舊擋下。
    /// </summary>
    [Fact]
    public void Auto_transition_on_a_trace_state_module_only_when_both_ends_count_the_same()
    {
        var p = Accounting();
        var sources = p["integrations"]!.AsArray().OfType<JsonObject>().SelectMany(g => g["traceTotals"]?.AsArray().OfType<JsonObject>() ?? [])
            .Where(t => (string?)t["module"] == "sinv-line").ToList();
        sources.Should().NotBeEmpty();
        sources.Should().OnlyContain(t => t["states"]!.AsArray().Select(x => (string?)x).Contains("settled"), "已結清也算已開票");
        sources[0]["states"] = new JsonArray("issued");
        Errors(p).Should().Contain(e => e.Contains("不能宣告改變累計的自動轉移") && e.Contains("sinv"));
    }

    [Fact]
    public void Builtin_accounting_passes_at_35()
    {
        var p = Accounting();
        ((int)p["formatVersion"]!).Should().Be(42);   // ac2r 會計 1.6.0 升到 42；35 是 s3c5
        Errors(p).Should().BeEmpty();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Aging_and_header_pick_need_format_35()
    {
        var p = Accounting();
        AppSchemaTests.StripFormat39(p);   // 會計 1.5.0 起用格式 39（fl1），先拿掉 39 的鍵才看得到 35 的錯
        p["formatVersion"] = 34;
        var errors = Errors(p);
        errors.Should().Contain(e => e.Contains("accArAging") && e.Contains("formatVersion 35"));
        errors.Should().Contain(e => e.Contains("receipt-line.invoice") && e.Contains("formatVersion 35"));
        Evaluator.Evaluate(p).IsValid.Should().BeFalse();

        AppSchemaTests.StripFormat35(p);
        Errors(p).Should().NotContain(e => e.Contains("formatVersion 35"), "拿掉格式 35 的寫法後只剩其他錯誤");
    }

    [Theory]
    [InlineData("[]", "帳齡分段要有 1 到")]
    [InlineData("[60, 30]", "由小到大")]
    [InlineData("[0, 30]", "由小到大")]
    public void Aging_breaks_must_be_increasing_positive_days(string breaks, string message)
    {
        var p = Accounting();
        AgingColumnGroup(p)["ageBreaks"] = JsonNode.Parse(breaks);
        Errors(p).Should().Contain(e => e.Contains(message));
    }

    [Fact]
    public void Breaks_only_with_the_age_bucket()
    {
        var p = Accounting();
        AgingColumnGroup(p)["bucket"] = "month";
        Errors(p).Should().Contain(e => e.Contains("只有帳齡分段"));
    }
}
