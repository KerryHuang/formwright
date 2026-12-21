using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 套件格式 33（#509，s3c 設計 §5.2、§18.4 I-13）：出廠記錄的參照欄位寫 {"by": 目標模組的唯一欄位, "value": 值}。
/// 32 以下整份拒絕（伺服器與 schema 同案）；33 的安裝前驗證（400）：by 不是唯一欄位或不存在、目標模組不在本積木包、
/// 被參照的出廠記錄排在後面或根本沒有。以內建 accounting 為基底，先拿掉它自己的過帳設定出廠記錄，再在測試裡加。
/// 安裝時解析與找不到時回滾由 WebAPITests 的 SeedReferenceTests 證明。
/// </summary>
public class AppFormat33Tests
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

    /// <summary>內建 accounting，只留科目的出廠記錄（拿掉參照寫法的出廠記錄）。</summary>
    private static JsonNode Accounting(int format = 33)
    {
        var p = JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), "accounting.app.json")))!;
        AppSchemaTests.StripFormat33(p);
        // s3c4 起還有發票格式的出廠記錄；只留科目，測試以第 41 筆起算
        foreach (var seed in Seeds(p).Where(s => (string?)s!["module"] != "account").ToList()) Seeds(p).Remove(seed);
        p["formatVersion"] = format;
        return p;
    }

    private static JsonArray Seeds(JsonNode p) => p["seedRecords"]!.AsArray();

    private static JsonObject Posting(string role, JsonNode account) => new()
    {
        ["module"] = "posting",
        ["values"] = new JsonObject { ["role"] = role, ["name"] = role, ["account"] = account }
    };

    private static JsonObject By(string by, string value) => new() { ["by"] = by, ["value"] = value };

    private const string Need33 = "formatVersion 33 才支援";

    [Fact]
    public void Builtin_accounting_passes_at_its_format()
    {
        var p = JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), "accounting.app.json")))!;
        ((int)p["formatVersion"]!).Should().BeGreaterThanOrEqualTo(33, "過帳設定出廠記錄用參照寫法（#509；s3c4 起是 34）");
        Errors(p.ToJsonString()).Should().BeEmpty();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Builtin_accounting_reference_seeds_are_rejected_at_32()
    {
        var p = JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), "accounting.app.json")))!;
        AppSchemaTests.StripFormat39(p);   // 會計 1.5.0 起用格式 39（fl1），先拿掉 39 的鍵才看得到 33 的錯
        p["formatVersion"] = 32;
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("seedRecords[") && e.Contains(Need33));
        Evaluator.Evaluate(p).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Reference_seed_value_needs_format_33()
    {
        var ok = Accounting();
        Seeds(ok).Add(Posting("ar", By("code", "1141")));
        Errors(ok.ToJsonString()).Should().BeEmpty();
        Evaluator.Evaluate(JsonNode.Parse(ok.ToJsonString())).IsValid.Should().BeTrue();

        var old = Accounting(32);
        Seeds(old).Add(Posting("ar", By("code", "1141")));
        Errors(old.ToJsonString()).Should().Contain(e => e.Contains("seedRecords[40].values.account") && e.Contains(Need33));
        Evaluator.Evaluate(JsonNode.Parse(old.ToJsonString())).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("name", "1141")]   // 欄位存在但沒有唯一檢查
    [InlineData("nope", "1141")]   // 欄位不存在
    [InlineData("postable", "true")]   // 不是文字欄位
    public void By_must_be_a_unique_text_field_of_the_target(string by, string value)
    {
        var p = Accounting();
        Seeds(p).Add(Posting("ar", By(by, value)));
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("seedRecords[40].values.account.by") && e.Contains("不是 account 的唯一欄位"));
    }

    /// <summary>只提醒、有條件、只在進入某狀態時驗、停用的 count 檢查都擋不住所有重複，不算唯一欄位。</summary>
    [Theory]
    [InlineData("severity")]
    [InlineData("where")]
    [InlineData("onEnter")]
    [InlineData("inactive")]
    public void Weak_count_check_does_not_make_a_field_unique(string variant)
    {
        var p = Accounting();
        var check = p["checks"]!.AsArray().Single(c => (string?)c!["code"] == "acc-account-code-unique")!.AsObject();
        switch (variant)
        {
            case "severity": check["severity"] = "warn"; break;
            case "where": check["where"] = JsonNode.Parse("""{ "field": "account.active", "op": "eq", "value": true }"""); break;
            case "onEnter": check["onEnter"] = JsonNode.Parse("""{ "status": "account.category", "states": ["asset"] }"""); break;
            case "inactive": check["active"] = false; break;
        }
        Seeds(p).Add(Posting("ar", By("code", "1141")));
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("seedRecords[40].values.account.by") && e.Contains("不是 account 的唯一欄位"), variant);
    }

    [Fact]
    public void Target_module_must_be_in_this_package()
    {
        var p = Accounting();
        Seeds(p).Add(new JsonObject
        {
            ["module"] = "bank",
            ["values"] = new JsonObject { ["name"] = "測試銀行", ["currency"] = By("code", "TWD") }
        });
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("seedRecords[40].values.currency") && e.Contains("目標模組必須在本積木包內"));
    }

    [Fact]
    public void Referenced_seed_must_come_first()
    {
        var p = Accounting();
        Seeds(p).Insert(0, Posting("ar", By("code", "1141")));
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("seedRecords[0].values.account") && e.Contains("第 6 筆") && e.Contains("排在本筆（第 1 筆）之前"));
    }

    [Fact]
    public void Self_reference_counts_as_out_of_order()
    {
        var p = Accounting();
        Seeds(p).Add(new JsonObject
        {
            ["module"] = "account",
            ["values"] = new JsonObject { ["code"] = "9001", ["name"] = "自己", ["category"] = "asset", ["parent"] = By("code", "9001") }
        });
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("seedRecords[40].values.parent") && e.Contains("排在本筆（第 41 筆）之前"));
    }

    [Fact]
    public void Value_without_a_matching_seed_is_rejected()
    {
        var p = Accounting();
        Seeds(p).Add(Posting("ar", By("code", "9999")));
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("seedRecords[40].values.account") && e.Contains("沒有 account.code 為「9999」的出廠記錄"));
    }

    [Theory]
    [InlineData("""{ "by": "code" }""")]
    [InlineData("""{ "by": "code", "value": 1141 }""")]
    [InlineData("""{ "by": "", "value": "1141" }""")]
    [InlineData("""{ "by": "code", "value": "1141", "extra": 1 }""")]
    [InlineData("\"1141\"")]
    [InlineData("1141")]
    public void Reference_seed_value_shape(string value)
    {
        var p = Accounting();
        Seeds(p).Add(Posting("ar", JsonNode.Parse(value)!));
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("seedRecords[40].values.account") && e.Contains("參照欄位要寫"));
    }

    /// <summary>審查必修：seedRecords 的項目不是物件（數字、字串、陣列）時，格式閘不能拋例外（API 會變 500），要回格式錯誤。</summary>
    [Theory]
    [InlineData(32, "1")]
    [InlineData(32, "\"x\"")]
    [InlineData(32, "[]")]
    [InlineData(33, "1")]
    [InlineData(33, "\"x\"")]
    [InlineData(33, "[]")]
    public void Non_object_seed_items_are_rejected_not_thrown(int format, string item)
    {
        var p = Accounting(format);
        Seeds(p).Add(JsonNode.Parse(item));
        var json = p.ToJsonString();
        var act = () => Errors(json);
        act.Should().NotThrow().Which.Should().NotBeEmpty();
    }

    [Fact]
    public void Object_value_on_a_non_reference_field_is_still_rejected()
    {
        var p = Accounting();
        Seeds(p).Add(new JsonObject { ["module"] = "posting", ["values"] = new JsonObject { ["role"] = By("code", "1141") } });
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("seedRecords[40].values.role") && e.Contains("型別不支援"));
    }
}
