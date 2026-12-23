using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Upgrade;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 套件格式 39（fl1 設計 §7）：欄位 config.editableAfterBooking（入帳後仍可補）。
/// 38 以下帶了整份拒絕（AppJson、schema 同案）；形狀（布林、計算欄位、明細模組、狀態欄位）由驗證器擋；
/// 被公式、事件、彙總、帶值引用的資格守衛在開啟存檔後由 AnnotationEligibility 判斷（AnnotationFieldTests、WebAPITests 的套件案例）。
/// 用臨時套件證明（鐵則 4：不依賴特定應用程式）。
/// </summary>
public class AppFormat39Tests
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

    private static JsonNode Package(int format = 39) => JsonNode.Parse($$"""
        {
          "format": "formwright-app", "formatVersion": {{format}},
          "manifest": { "id": "fl1-temp", "version": "1.0.0", "name": { "zh-TW": "臨時" } },
          "modules": [
            { "code": "doc", "key": "fl1-doc", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "表頭" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "主旨" }, "config": {} },
                { "code": "amount", "type": "decimal", "label": { "zh-TW": "金額" }, "config": {} },
                { "code": "filed", "type": "boolean", "label": { "zh-TW": "已歸檔" }, "config": { "editableAfterBooking": true } },
                { "code": "x2", "type": "formula", "label": { "zh-TW": "兩倍" }, "config": { "formula": "{amount} * 2", "resultType": "number" } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" }, "config": {},
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" } }, { "code": "done", "label": { "zh-TW": "完成" } } ] } ] } ] },
            { "code": "line", "key": "fl1-line", "name": { "zh-TW": "明細" }, "kind": "standalone", "titleField": "item",
              "blocks": [ { "code": "main", "label": { "zh-TW": "明細" }, "fields": [
                { "code": "doc", "type": "reference", "label": { "zh-TW": "單據" }, "config": { "refTarget": { "kind": "module", "key": "doc" }, "relation": "detail" } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "checked", "type": "boolean", "label": { "zh-TW": "勾" }, "config": {} } ] } ] } ],
          "workflows": [ { "module": "doc", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "done" } ], "transitions": [ { "from": "draft", "to": "done" } ] } ]
        }
        """)!;

    private static JsonObject Field(JsonNode p, string module, string code) =>
        p["modules"]!.AsArray().OfType<JsonObject>().Single(m => (string?)m["code"] == module)["blocks"]!.AsArray()
            .OfType<JsonObject>().SelectMany(b => b["fields"]!.AsArray().OfType<JsonObject>()).Single(f => (string?)f["code"] == code);

    [Fact]
    public void Current_format_is_39()
    {
        AppPackageData.CurrentFormatVersion.Should().BeGreaterThanOrEqualTo(39);   // s4p3 升到 40，本意是 39 的鍵合法
        AppPackageValidator.AnnotationFormatVersion.Should().Be(39);
    }

    [Fact]
    public void Standalone_package_can_flag_a_header_field()
    {
        var p = Package();
        Errors(p).Should().BeEmpty();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue();
    }

    /// <summary>格式閘：38 帶 editableAfterBooking 整份拒絕（AppJson 與 schema；值是 false 也算）；拿掉後合法。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Editable_after_booking_needs_format_39(bool value)
    {
        var p = Package(38);
        Field(p, "doc", "filed")["config"]!["editableAfterBooking"] = value;
        Errors(p).Should().ContainSingle().Which.Should().Contain("config.editableAfterBooking").And.Contain("formatVersion 39");
        Evaluator.Evaluate(p).IsValid.Should().BeFalse();

        AppSchemaTests.StripFormat39(p);
        Errors(p).Should().BeEmpty();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("doc", "x2", "不能用在公式、彙總、自動編號、附件欄位")]
    [InlineData("doc", "status", "狀態欄位不能設 config.editableAfterBooking")]
    [InlineData("line", "checked", "只有表頭模組的欄位能設 config.editableAfterBooking")]
    public void Ineligible_shapes_are_rejected(string module, string field, string message)
    {
        var p = Package();
        Field(p, module, field)["config"]!["editableAfterBooking"] = true;
        Errors(p).Should().Contain(e => e.Contains(field) && e.Contains(message));
    }

    [Fact]
    public void Non_boolean_value_is_rejected_by_validator_and_schema()
    {
        var p = Package();
        Field(p, "doc", "filed")["config"]!["editableAfterBooking"] = "yes";
        Errors(p).Should().Contain(e => e.Contains("config.editableAfterBooking 要寫 true 或 false"));
        Evaluator.Evaluate(p).IsValid.Should().BeFalse();
    }

    /// <summary>格式 39 起一般積木包可以把自己的欄位標 active: false 退役（只收 false）；38 以下照舊拒絕。</summary>
    [Fact]
    public void Retiring_an_own_field_needs_format_39_and_only_false()
    {
        var p = Package();
        Field(p, "doc", "x2")["active"] = false;
        Errors(p).Should().BeEmpty();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue();

        Field(p, "doc", "x2")["active"] = true;
        Errors(p).Should().Contain(e => e.Contains("doc.x2.active") && e.Contains("只能設 false 退役"));
        Evaluator.Evaluate(p).IsValid.Should().BeFalse("schema 與伺服器同一份判斷（審查 P2-01）");

        var old = Package(38);
        AppSchemaTests.StripFormat39(old);
        Field(old, "doc", "x2")["active"] = false;
        Errors(old).Should().Contain("doc.x2.active: 只有主檔積木包的模組與 contributions 的欄位可以設 active");
        Evaluator.Evaluate(old).IsValid.Should().BeFalse("schema 與伺服器同一份判斷（審查 P2-01）");
    }

    /// <summary>
    /// 審查 N8：一般積木包模組欄位的 active 六種寫法，schema 與伺服器判斷一致——格式 39 只收 JSON false（省略也行），
    /// null、字串、數字、true 都拒絕；38 以下只有省略能過。null 以前被伺服器當成沒寫而收下，現在依原始 JSON 的鍵拒絕。
    /// </summary>
    [Theory]
    [InlineData("null", 39, false)]
    [InlineData("\"false\"", 39, false)]
    [InlineData("0", 39, false)]
    [InlineData("true", 39, false)]
    [InlineData("false", 39, true)]
    [InlineData(null, 39, true)]
    [InlineData("null", 38, false)]
    [InlineData("\"false\"", 38, false)]
    [InlineData("0", 38, false)]
    [InlineData("true", 38, false)]
    [InlineData("false", 38, false)]
    [InlineData(null, 38, true)]
    public void Field_active_inputs_agree_between_schema_and_server(string? active, int format, bool accepted)
    {
        var p = Package(format);
        if (format < 39) AppSchemaTests.StripFormat39(p);
        if (active is not null) Field(p, "doc", "x2")["active"] = JsonNode.Parse(active);

        var server = Errors(p);
        var schema = Evaluator.Evaluate(p).IsValid;

        (server.Count == 0).Should().Be(accepted, string.Join("；", server));
        schema.Should().Be(accepted, "schema 與伺服器同一份判斷");
        if (active == "null") server.Should().Contain(e => e.Contains("doc.x2.active"));
    }

    /// <summary>審查 N8：主檔積木包模組欄位的 active 契約不變（收 true／false，null 不另擋）。</summary>
    [Fact]
    public void Master_package_field_active_contract_is_unchanged()
    {
        var p = Package();
        p["manifest"]!["kind"] = "master";
        Field(p, "doc", "x2")["active"] = null;
        Errors(p).Should().NotContain(e => e.Contains("doc.x2.active"));
    }

    /// <summary>審查 P2-01：整合欄位不收 editableAfterBooking，schema 與伺服器同案拒絕。</summary>
    [Fact]
    public void Integration_fields_cannot_be_annotations_in_schema_or_server()
    {
        var p = Package();
        p["integrations"] = JsonNode.Parse("""
            [ { "code": "i1", "name": { "zh-TW": "整合" }, "with": [ { "id": "fl1-other", "modules": ["x"] } ], "onPartnerClosed": "skip",
                "fields": [ { "module": "doc", "block": "main", "code": "flag", "type": "boolean", "label": { "zh-TW": "旗標" }, "config": {} } ] } ]
            """);
        Evaluator.Evaluate(p).IsValid.Should().BeTrue("對照組：沒有新鍵時 schema 合法");
        Errors(p).Should().NotContain(e => e.Contains("editableAfterBooking"));

        p["integrations"]![0]!["fields"]![0]!["config"]!["editableAfterBooking"] = true;
        Errors(p).Should().Contain(e => e.Contains("整合欄位的 config 不收 \"editableAfterBooking\""));
        Evaluator.Evaluate(p).IsValid.Should().BeFalse();
    }

    /// <summary>升級比對涵蓋新屬性；false 與沒寫視同相同（不列差異）。</summary>
    [Fact]
    public void Upgrade_items_compare_editable_after_booking()
    {
        var data = AppJson.Parse(Package().ToJsonString()).V2!;
        var items = UpgradeItems.Extract(data, _ => null, _ => true);
        items["field:doc.filed"].Props["config.editableAfterBooking"]!.ToJsonString().Should().Be("true");
        items["field:doc.amount"].Props.Should().NotContainKey("config.editableAfterBooking");

        var off = Package();
        Field(off, "doc", "filed")["config"]!["editableAfterBooking"] = false;
        UpgradeItems.Extract(AppJson.Parse(off.ToJsonString()).V2!, _ => null, _ => true)["field:doc.filed"].Props
            .Should().NotContainKey("config.editableAfterBooking");
    }
}
