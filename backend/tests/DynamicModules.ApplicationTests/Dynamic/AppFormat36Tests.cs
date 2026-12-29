using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 套件格式 36（s4p1，s4p 設計 §4.1、§12.1）：明細轉換的依欄位分組（lines.groupBy，K-01）與表頭彙總（lines.headerFromLines）。
/// 35 以下整份拒絕（AppJson、驗證器、schema 同案）；表頭轉換寫分組不論格式都拒絕（T-P05）。
/// 執行由 WebAPITests 的 ConversionGroupByTests（臨時模組）與 PurchaseRequisitionTests（請購轉採購單）證明。
/// </summary>
public class AppFormat36Tests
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

    private static JsonNode Purchase() => JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), "purchase.app.json")))!;

    private static JsonObject PrToPo(JsonNode p) =>
        p["conversions"]!.AsArray().OfType<JsonObject>().Single(c => (string)c["code"]! == "pur-pr-to-po");

    [Fact]
    public void Builtin_purchase_passes_at_current_format()
    {
        var p = Purchase();
        ((int)p["formatVersion"]!).Should().Be(AppPackageValidator.PlanFormatVersion);   // s4p4 安全庫存補貨升到 41；36 是 s4p1
        Errors(p).Should().BeEmpty();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue();
        var lines = PrToPo(p)["lines"]!;
        lines["groupBy"]!.ToJsonString().Should().Be("""[{"field":"pr-line.supplier","to":"po.supplier"}]""");
        lines["headerFromLines"]!.ToJsonString().Should().Be("""[{"fn":"min","from":"pr-line.needDate","to":"po.expectedDate"}]""");
    }

    /// <summary>格式閘：格式 35 帶 groupBy／headerFromLines 整份拒絕（AppJson 與 schema）；拿掉新鍵後不再有格式 36 的錯誤。</summary>
    [Fact]
    public void Group_keys_need_format_36()
    {
        var p = Purchase();
        p["formatVersion"] = 35;
        var errors = Errors(p);
        errors.Should().ContainSingle().Which.Should().Contain("formatVersion 36").And.Contain("pur-pr-to-po");
        Evaluator.Evaluate(p).IsValid.Should().BeFalse();

        AppSchemaTests.StripFormat36(p);
        Errors(p).Should().NotContain(e => e.Contains("formatVersion 36"));
    }

    /// <summary>T-P05：表頭轉換（根層或 header 裡）寫分組，不論格式都拒絕；schema 也不收。</summary>
    [Theory]
    [InlineData("root")]
    [InlineData("header")]
    public void Header_conversion_cannot_group(string where)
    {
        var p = Purchase();
        var c = PrToPo(p);
        var target = where == "root" ? c : c["header"]!.AsObject();
        target["groupBy"] = JsonNode.Parse("""[{"field":"pr-line.supplier","to":"po.supplier"}]""");
        Errors(p).Should().Contain(e => e.Contains("表頭轉換不能分組"));
        Evaluator.Evaluate(p).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("""[]""", "要有 1～3 項")]
    [InlineData("""[{"row":true},{"field":"pr-line.supplier","to":"po.supplier"}]""", "只能單獨一項")]
    [InlineData("""[{"field":"pr-line.supplier","to":"po-line.item"}]""", "必須是目標模組 po 的表頭欄位")]
    [InlineData("""[{"field":"po.supplier","to":"po.supplier"}]""", "必須是來源明細模組 pr-line 的欄位")]
    [InlineData("""[{"field":"pr-line.supplier"}]""", "要寫 field 與 to")]
    public void Group_shape_is_checked(string groupBy, string message)
    {
        var p = Purchase();
        PrToPo(p)["lines"]!["groupBy"] = JsonNode.Parse(groupBy);
        Errors(p).Should().Contain(e => e.Contains(message));
    }

    [Theory]
    [InlineData("""[{"fn":"sum","from":"pr-line.needDate","to":"po.expectedDate"}]""", "只能是 min 或 max")]
    [InlineData("""[]""", "至少一項")]
    public void Header_from_lines_shape_is_checked(string aggregates, string message)
    {
        var p = Purchase();
        PrToPo(p)["lines"]!["headerFromLines"] = JsonNode.Parse(aggregates);
        Errors(p).Should().Contain(e => e.Contains(message));
    }

    [Fact]
    public void Header_from_lines_needs_group_by()
    {
        var p = Purchase();
        PrToPo(p)["lines"]!.AsObject().Remove("groupBy");
        Errors(p).Should().Contain(e => e.Contains("要和 groupBy 一起用"));
    }
}
