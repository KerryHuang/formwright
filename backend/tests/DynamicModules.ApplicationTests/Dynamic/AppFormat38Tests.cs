using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Upgrade;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 套件格式 38（gr1，gr1 設計 §5.2、§5.3；T-GR15 套件部分、T-GR23）：狀態的 editGroups（可修改的群組）。
/// 37 以下帶了整份拒絕（AppJson、驗證器、schema 同案）；空清單、唯讀狀態、沒宣告的群組、重複不論格式都拒絕。
/// 執行由 WebAPITests 的 StateEditGroupTests（臨時模組）、PurchaseRequisitionTests（請購單）、AppUpgradeFlowTests.EditGroups（開啟、匯出、升級）證明。
/// </summary>
public class AppFormat38Tests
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

    private static JsonObject State(JsonNode p, string module, string option) =>
        p["workflows"]!.AsArray().OfType<JsonObject>().Single(w => (string?)w["module"] == module)["states"]!.AsArray()
            .OfType<JsonObject>().Single(s => (string?)s["option"] == option);

    [Fact]
    public void Builtin_purchase_limits_submitted_and_ordered_requisitions()
    {
        var p = Purchase();
        ((int)p["formatVersion"]!).Should().BeGreaterThanOrEqualTo(38);
        Errors(p).Should().BeEmpty();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue();
        State(p, "pr", "submitted")["editGroups"]!.ToJsonString().Should().Be("""["buyer","manager"]""");
        State(p, "pr", "ordered")["editGroups"]!.ToJsonString().Should().Be("""["buyer","manager"]""");
        State(p, "pr", "draft").ContainsKey("editGroups").Should().BeFalse("草稿不限群組");
        State(p, "po", "draft").ContainsKey("editGroups").Should().BeFalse("採購單本段不套用（§1.3）");
    }

    /// <summary>格式閘：格式 37 帶 editGroups 整份拒絕（AppJson 與 schema）；拿掉後合法。</summary>
    [Fact]
    public void Edit_groups_need_format_38()
    {
        var p = Purchase();
        p["formatVersion"] = 37;
        Errors(p).Should().ContainSingle().Which.Should().Contain("workflows[pr].states[submitted].editGroups: formatVersion 38")
            .And.Contain("workflows[pr].states[ordered].editGroups: formatVersion 38");
        Evaluator.Evaluate(p).IsValid.Should().BeFalse();

        AppSchemaTests.StripFormat38(p);
        Errors(p).Should().BeEmpty();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("submitted", """[]""", "至少要有一個群組")]
    [InlineData("submitted", """["buyer","buyer"]""", "群組不能重複")]
    [InlineData("submitted", """["nobody"]""", "群組 nobody 沒有在 groups 宣告")]
    [InlineData("closed", """["buyer"]""", "唯讀狀態不能再設可修改的群組")]
    [InlineData("cancelled", """["buyer"]""", "唯讀狀態不能再設可修改的群組")]
    public void Invalid_edit_groups_are_rejected(string option, string groups, string message)
    {
        var p = Purchase();
        State(p, "pr", option)["editGroups"] = JsonNode.Parse(groups);
        Errors(p).Should().Contain(e => e.Contains($"workflows[pr].states[{option}].editGroups") && e.Contains(message));
    }

    /// <summary>
    /// P2-01：格式 38 明確寫 editGroups: null 在原始 JSON 層拒絕（反序列化後 null 和沒寫分不出來，會被當成不限）；
    /// schema 同樣不收（type 只有 array），兩邊一致。
    /// </summary>
    [Fact]
    public void Explicit_null_edit_groups_is_rejected_by_raw_json_and_schema()
    {
        var p = Purchase();
        State(p, "pr", "submitted")["editGroups"] = null;
        p.ToJsonString().Should().Contain("\"editGroups\":null");
        AppJson.Parse(p.ToJsonString()).Errors.Should().ContainSingle()
            .Which.Should().Contain("workflows[pr].states[submitted].editGroups: 不能是 null");
        Evaluator.Evaluate(p).IsValid.Should().BeFalse();
    }

    /// <summary>schema 也不收空清單與重複（唯讀與群組宣告由伺服器檢查）。</summary>
    [Theory]
    [InlineData("""[]""")]
    [InlineData("""["buyer","buyer"]""")]
    public void Schema_rejects_empty_or_duplicate(string groups)
    {
        var p = Purchase();
        State(p, "pr", "submitted")["editGroups"] = JsonNode.Parse(groups);
        Evaluator.Evaluate(p).IsValid.Should().BeFalse();
    }

    /// <summary>空系統只開臨時模組也能用 editGroups（鐵則 4：不依賴特定應用程式）。</summary>
    [Fact]
    public void Standalone_package_can_use_edit_groups()
    {
        var p = JsonNode.Parse("""
            {
              "format": "formwright-app", "formatVersion": 38,
              "manifest": { "id": "gr1-temp", "version": "1.0.0", "name": { "zh-TW": "臨時" } },
              "groups": [ { "code": "a", "name": { "zh-TW": "甲" } } ],
              "modules": [ { "code": "tmp", "key": "gr1-tmp", "name": { "zh-TW": "臨時單" }, "kind": "standalone", "titleField": "title",
                "blocks": [ { "code": "main", "label": { "zh-TW": "表頭" }, "fields": [
                  { "code": "title", "type": "text", "label": { "zh-TW": "主旨" }, "config": {} },
                  { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" }, "config": {},
                    "options": [ { "code": "open", "label": { "zh-TW": "進行中" } }, { "code": "sent", "label": { "zh-TW": "已送出" } } ] } ] } ],
                "permissions": [ { "group": "a", "scope": "all", "privileges": { "read": true, "add": true, "edit": true } } ] } ],
              "workflows": [ { "module": "tmp", "statusField": "status", "initial": "open",
                "states": [ { "option": "open" }, { "option": "sent", "editGroups": ["a"] } ],
                "transitions": [ { "from": "open", "to": "sent", "groups": ["a"] } ] } ]
            }
            """)!;
        Errors(p).Should().BeEmpty();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue();
    }

    /// <summary>升級比對：可修改群組換成群組 id 比對；全部沒對應（空清單）和沒寫（不限）是不同的值。</summary>
    [Fact]
    public void Upgrade_items_compare_edit_groups_by_group_id()
    {
        var data = AppJson.Parse(Purchase().ToJsonString()).V2!;
        var state = data.Workflows.Single(w => w.Module == "pr").States.Single(s => s.Option == "submitted");
        state.EditGroupIdsOf(g => g == "buyer" ? 7 : g == "manager" ? 9 : null).Should().Equal(7, 9);
        state.EditGroupIdsOf(_ => null).Should().NotBeNull().And.BeEmpty();
        (state with { EditGroups = null }).EditGroupIdsOf(_ => 1).Should().BeNull();

        long? Mapped(string g) => g == "buyer" ? 7 : g == "manager" ? 9 : null;
        var items = UpgradeItems.Extract(data, Mapped, _ => true);
        items["state:pr.submitted"].Props["editGroups"]!.ToJsonString().Should().Be("[7,9]");
        items["state:pr.draft"].Props.Should().NotContainKey("editGroups");
        UpgradeItems.Extract(data, _ => null, _ => true)["state:pr.submitted"].Props["editGroups"]!.ToJsonString()
            .Should().Be($"\"{UpgradeItems.EditGroupsNone}\"", "全部沒對應是空清單，不能和沒寫（不限）比成相同");
    }
}
