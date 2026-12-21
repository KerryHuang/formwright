using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 套件格式 34（s3c4，s3c 設計 §6.5、§7.3）：事件 set[].from 的 $self、整合欄位 derivedFrom 讀夥伴模組的欄位、
/// 整合欄位 linePick 的 multiple／match／defaults。33 以下整份拒絕；34 的形狀驗證（400）。安裝與執行由 WebAPITests 的
/// AccountingSalesInvoiceTests（會計用途）與 SelfSourceCoreTests（測試套件的第二用途）證明。
/// </summary>
public class AppFormat34Tests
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

    private static JsonObject Event(JsonNode p, string code) =>
        p["events"]!.AsArray().OfType<JsonObject>().Single(e => (string)e["code"]! == code);

    private static JsonObject Integration(JsonNode p, string code) =>
        p["integrations"]!.AsArray().OfType<JsonObject>().Single(g => (string)g["code"]! == code);

    private static JsonObject IntegrationField(JsonNode p, string integration, string module, string code) =>
        Integration(p, integration)["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string)f["module"]! == module && (string)f["code"]! == code);

    /// <summary>開立事件應收那一列的 $self（分錄帶來源發票）。</summary>
    private static JsonObject SelfSet(JsonNode p) =>
        Event(p, "acc-sinv-issue")["effects"]![0]!["lines"]![0]!["set"]!.AsArray().OfType<JsonObject>()
            .Single(s => (string?)s["from"]?["field"] == "$self");

    [Fact]
    public void Builtin_accounting_passes_at_34_or_later()
    {
        var p = Accounting();
        ((int)p["formatVersion"]!).Should().BeGreaterThanOrEqualTo(34, "s3c5 起會計用格式 35");
        Errors(p).Should().BeEmpty();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Self_needs_format_34()
    {
        var p = Accounting();
        AppSchemaTests.StripFormat39(p);   // 會計 1.5.0 起用格式 39（fl1），先拿掉 39 的鍵才看得到 34 的錯
        p["formatVersion"] = 33;
        Errors(p).Should().Contain(e => e.Contains("$self") && e.Contains("formatVersion 34"));
    }

    [Fact]
    public void Partner_derived_from_needs_format_34()
    {
        var p = Accounting();
        p["formatVersion"] = 33;
        // 拿掉 $self 的影響，只看 derivedFrom
        AppSchemaTests.StripFormat34(p);
        var again = Accounting();
        AppSchemaTests.StripFormat39(again);
        again["formatVersion"] = 33;
        foreach (var s in again["events"]!.AsArray().OfType<JsonObject>().SelectMany(e => e["effects"]!.AsArray().OfType<JsonObject>())
                     .SelectMany(fx => new[] { fx["set"] }.Concat((fx["lines"] as JsonArray ?? []).Select(l => l!["set"])).OfType<JsonArray>()))
            foreach (var x in s.OfType<JsonObject>().Where(x => (string?)x["from"]?["field"] == "$self").ToList()) s.Remove(x);
        Errors(again).Should().Contain(e => e.Contains("derivedFrom") && e.Contains("formatVersion 34"));
        Errors(p).Should().BeEmpty("拿掉格式 34 的寫法後在 33 合法");
    }

    [Fact]
    public void Integration_line_pick_multiple_is_rejected_below_34()
    {
        var p = Accounting();
        AppSchemaTests.StripFormat34(p);
        p["formatVersion"] = 33;
        var pick = IntegrationField(p, "fromInventory", "sinv-line", "shipmentLine")["config"]!["linePick"]!.AsObject();
        pick["multiple"] = true;
        Errors(p).Should().Contain(e => e.Contains("linePick") && e.Contains("multiple"));
    }

    [Fact]
    public void Self_must_be_header_side_in_create()
    {
        var p = Accounting();
        SelfSet(p)["from"]!["side"] = "line";
        Errors(p).Should().Contain(e => e.Contains("$self 的 side 必須是 header"));

        var q = Accounting();
        var reverse = Event(q, "acc-sinv-void")["effects"]![0]!.AsObject();
        reverse["set"] = new JsonArray(new JsonObject { ["to"] = "voucher.summary", ["from"] = new JsonObject { ["side"] = "header", ["field"] = "$self" } });
        Errors(q).Should().Contain(e => e.Contains("$self 只能用在 create 效果"));
    }

    [Fact]
    public void Partner_derived_from_must_name_a_partner_in_the_same_integration()
    {
        var p = Accounting();
        var field = IntegrationField(p, "fromSalesInventory", "sinv-line", "shipOrderLine");
        field["config"]!["derivedFrom"]!["field"] = "inventory/shipment.customer";
        Errors(p).Should().Contain(e => e.Contains("derivedFrom.field") && e.Contains("inventory/shipment-line."));

        // 追溯指向夥伴、但夥伴不在這個整合：只有 sales 的整合不能讀 inventory 的欄位
        var q = Accounting();
        var bad = IntegrationField(q, "fromSalesInventory", "sinv-line", "shipOrderLine").DeepClone().AsObject();
        Integration(q, "fromSales")["fields"]!.AsArray().Add(bad);
        bad["code"] = "shipOrderLine2";
        Errors(q).Should().Contain(e => e.Contains("derivedFrom.trace") && e.Contains("夥伴模組"));
    }
}
