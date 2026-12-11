using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 套件格式 28 的欄位 config.fromUser（hr1a，HRM 設計 §7.2、§18.1）：27 以下帶了整份拒絕（伺服器與 schema 同案）；
/// 形狀 { field, mode }、本欄參照核心部門、依據是同模組使用者欄位、不能在明細模組。以內建 maintenance 的報修部門當基底。
/// </summary>
public class AppFromUserFormatTests
{
    private static readonly JsonSchema Evaluator = JsonSchema.FromText(File.ReadAllText(Path.Combine(FindApps(), "app.schema.json")));

    private static string FindApps()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) return Path.Combine(dir.FullName, "apps");
        throw new FileNotFoundException("找不到 apps/app.schema.json");
    }

    private static List<string> Errors(string json)
    {
        var parsed = AppJson.Parse(json);
        if (parsed.Errors.Count > 0) return parsed.Errors.ToList();
        return AppPackageValidator.Validate(parsed.V2!).Errors.ToList();
    }

    private static JsonNode Maintenance() => JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), "maintenance.app.json")))!;

    private static JsonObject Field(JsonNode package, string module, string code) =>
        package["modules"]!.AsArray().Single(m => (string?)m!["code"] == module)!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == code)!.AsObject();

    [Fact]
    public void Maintenance_ReportingDepartment_PassesBothGates()
    {
        var json = Maintenance().ToJsonString();
        Errors(json).Should().BeEmpty();
        Evaluator.Evaluate(JsonNode.Parse(json)).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Format27_WithFromUser_IsRejectedByServerAndSchema()
    {
        var p = Maintenance();
        p["formatVersion"] = 27;
        // 格式 29 的檢視鍵（display、board）在解析時就整份拒絕，先剝掉，只驗 fromUser
        foreach (var view in p["modules"]!.AsArray().SelectMany(m => m!["views"]?.AsArray() ?? []).OfType<JsonObject>())
        {
            view.Remove("display");
            view.Remove("board");
        }
        var json = p.ToJsonString();
        Errors(json).Should().Contain(e => e.Contains("fromUser") && e.Contains("formatVersion 28 才支援"));
        Evaluator.Evaluate(JsonNode.Parse(json)).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("mode", "always", "follow 或 snapshot")]
    [InlineData("field", "description", "必須是同模組的使用者欄位")]
    [InlineData("extra", "x", "不認得")]
    public void FromUser_BadShape_IsRejected(string key, string value, string expected)
    {
        var p = Maintenance();
        Field(p, "repair", "requesterDept")["config"]!["fromUser"]![key] = value;
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains(expected));
    }

    [Fact]
    public void FromUser_OnNonDepartmentReference_IsRejected()
    {
        var p = Maintenance();
        var config = Field(p, "repair", "equipment")["config"]!.AsObject();
        config["fromUser"] = new JsonObject { ["field"] = "requester", ["mode"] = "snapshot" };
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("只能設在參照核心部門"));
    }
}
