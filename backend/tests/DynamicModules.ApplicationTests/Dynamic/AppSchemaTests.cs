using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// apps/app.schema.json 是對外的最上層契約（套件設計 §15）：套件 record 的每個 section 都要列在 schema 裡，
/// formatVersion 的上限跟著 CurrentFormatVersion，防止 schema 再度落後（計畫 J12）。
/// </summary>
public class AppSchemaTests
{
    private static string SchemaPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "apps", "app.schema.json");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("找不到 apps/app.schema.json");
    }

    private static JsonElement Schema() => JsonDocument.Parse(File.ReadAllText(SchemaPath())).RootElement.Clone();

    private static readonly JsonSchema Evaluator = JsonSchema.FromText(File.ReadAllText(SchemaPath()));

    /// <summary>
    /// 拿內建積木包改 formatVersion 與第一個明細轉換的 lines.tolerancePercent，回傳 schema 與後端各自的判定。
    /// percent 是要寫進去的 JSON 字面值，C# null 表示不加鍵。後端只看指到這個鍵的錯誤；schema 判整份（不加鍵的案例保證基底整份合法）。
    /// </summary>
    private static (bool Schema, bool Server) Judge(bool integration, int format, string? percent)
    {
        var file = Path.Combine(Path.GetDirectoryName(SchemaPath())!, integration ? "inventory.app.json" : "sales.app.json");
        var package = JsonNode.Parse(File.ReadAllText(file))!;
        package["formatVersion"] = format;
        var owner = integration ? package["integrations"]!.AsArray().First(x => x!["conversions"] is not null)! : package;
        var lines = owner["conversions"]!.AsArray().First(c => c!["lines"] is not null)!["lines"]!.AsObject();
        if (percent is not null) lines["tolerancePercent"] = JsonNode.Parse(percent);

        var parsed = AppJson.Parse(package.ToJsonString());
        parsed.Errors.Should().BeEmpty();
        var server = !AppPackageValidator.Validate(parsed.V2!).Errors.Any(e => e.Contains("lines.tolerancePercent"));
        return (Evaluator.Evaluate(package).IsValid, server);
    }

    [Theory]
    [InlineData(14, null, true)]
    [InlineData(14, "5", true)]
    [InlineData(14, "2.5", true)]
    [InlineData(14, "2.55", true)]
    [InlineData(14, "0.07", true)]
    [InlineData(14, "99.99", true)]
    [InlineData(14, "0", true)]
    [InlineData(14, "100", true)]
    [InlineData(14, "null", true)]
    [InlineData(13, null, true)]
    [InlineData(13, "null", true)]   // 同 lines.where：顯式 null 視同沒寫
    [InlineData(13, "5", false)]
    [InlineData(13, "0", false)]
    [InlineData(12, "5", false)]
    [InlineData(14, "101", false)]
    [InlineData(14, "-1", false)]
    public void AppSchema_TolerancePercent_AgreesWithServer(int format, string? percent, bool valid)
    {
        foreach (var integration in new[] { false, true })
            Judge(integration, format, percent).Should().Be((valid, valid), $"integration={integration}");
    }

    /// <summary>
    /// 已知差異（#185）：兩位小數只寫在 description。multipleOf: 0.01 在 ajv 會把 0.07、2.55 這類合法值判錯
    /// （0.00～100.00 有 1363 個），標錯合法值比漏標嚴重；匯入時後端照樣拒絕。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppSchema_TolerancePercent_ThreeDecimals_OnlyServerRejects(bool integration) =>
        Judge(integration, 14, "2.555").Should().Be((true, false));

    /// <summary>已知差異（#185）：後端的 JSON 讀取器整份套件都收「字串寫的數字」，schema 只收數字（照正規寫法提示）。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppSchema_TolerancePercent_NumberAsString_OnlySchemaRejects(bool integration) =>
        Judge(integration, 14, "\"5\"").Should().Be((false, true));

    /// <summary>會寫進檔案的屬性：可設定的公開屬性（IsMaster 這類計算屬性不序列化）。</summary>
    private static IEnumerable<string> Properties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite).Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name));

    private static IEnumerable<string> Keys(JsonElement properties) => properties.EnumerateObject().Select(p => p.Name);

    [Fact]
    public void AppSchema_TopLevelCoversEveryPackageSection()
    {
        var schema = Schema();
        Keys(schema.GetProperty("properties")).Should().Contain(Properties(typeof(AppPackageData)));
        schema.GetProperty("properties").GetProperty("formatVersion").GetProperty("enum").EnumerateArray().Select(v => v.GetInt32())
            .Should().Equal(Enumerable.Range(AppPackageData.MinFormatVersion, AppPackageData.CurrentFormatVersion - AppPackageData.MinFormatVersion + 1));

        // manifest 與 requires 也是 additionalProperties: false，格式 6 的 kind、requires.masters 要在
        var manifest = schema.GetProperty("$defs").GetProperty("manifest").GetProperty("properties");
        Keys(manifest).Should().Contain(Properties(typeof(AppManifest)));
        Keys(manifest.GetProperty("requires").GetProperty("properties")).Should().Contain(Properties(typeof(AppManifestRequires)));
    }

    [Fact]
    public void AppSchema_ApprovalFlowCoversBothShapes()
    {
        // 格式 9 的流程圖（fg6）：approvalFlows 的項目、節點、連線、通知收件人與範本也是 additionalProperties: false，record 的屬性都要在
        var defs = Schema().GetProperty("$defs");
        Keys(defs.GetProperty("approvalFlow").GetProperty("properties")).Should().Contain(Properties(typeof(AppApprovalFlow)));
        Keys(defs.GetProperty("approvalStage").GetProperty("properties")).Should().Contain(Properties(typeof(AppApprovalStage)));
        Keys(defs.GetProperty("approverSource").GetProperty("properties")).Should().Contain(Properties(typeof(AppApproverSource)));
        Keys(defs.GetProperty("approvalNode").GetProperty("properties")).Should().Contain(Properties(typeof(AppApprovalNode)));
        Keys(defs.GetProperty("approvalEdge").GetProperty("properties")).Should().Contain(Properties(typeof(AppApprovalEdge)));
        Keys(defs.GetProperty("notifyRecipient").GetProperty("properties")).Should().Contain(Properties(typeof(AppNotifyRecipient)));
        Keys(defs.GetProperty("notifyTemplate").GetProperty("properties")).Should().Contain(Properties(typeof(AppNotifyTemplate)));
        defs.GetProperty("notifyRecipient").GetProperty("properties").GetProperty("kind").GetProperty("enum").EnumerateArray()
            .Select(v => v.GetString()).Should().Equal("group", "initiator", "initiatorManager");
    }

    [Fact]
    public void AppSchema_FormatVersionBindsFlowShape()
    {
        // 與 AppPackageValidator.V8 一致（審查 🟢1）：格式 9 起 approvalFlows 只收 graph，格式 8 以下只收 sequence；schema 不比 C# 寬
        string? ShapeWhen(string bound, int value) => Schema().GetProperty("allOf").EnumerateArray()
            .Where(x => x.TryGetProperty("if", out var c) && c.GetProperty("properties").GetProperty("formatVersion").TryGetProperty(bound, out var v) && v.GetInt32() == value)
            .Select(x => x.GetProperty("then").GetProperty("properties").GetProperty("approvalFlows").GetProperty("items").GetProperty("properties")
                .GetProperty("shape").GetProperty("const").GetString())
            .SingleOrDefault();
        ShapeWhen("minimum", 9).Should().Be("graph");
        ShapeWhen("maximum", 8).Should().Be("sequence");
    }

    [Fact]
    public void AppSchema_Format10_LocaleKeysAreCodes_ReportNameAndFieldFlag()
    {
        // 名稱多語設計 §8：$defs/i18n 的語系鍵從四語 enum 改成代碼格式的 pattern（同 LocaleCode）；schema 只會比 C# 寬，格式 2–9 的四語限制在伺服器
        var defs = Schema().GetProperty("$defs");
        defs.GetProperty("i18n").GetProperty("propertyNames").GetProperty("$ref").GetString().Should().Be("#/$defs/localeCode");
        var pattern = new System.Text.RegularExpressions.Regex(defs.GetProperty("localeCode").GetProperty("pattern").GetString()!);
        foreach (var ok in new[] { "zh-TW", "ja", "zh-Hant-HK", "es-419" }) pattern.IsMatch(ok).Should().BeTrue(ok);
        foreach (var bad in new[] { "JA", "zh_TW", "x" }) pattern.IsMatch(bad).Should().BeFalse(bad);

        Keys(defs.GetProperty("report").GetProperty("properties")).Should().Contain(Properties(typeof(AppPackageReport)));
        var name = defs.GetProperty("report").GetProperty("properties").GetProperty("name").GetProperty("oneOf").EnumerateArray().ToList();
        name.Select(x => x.GetProperty("type").GetString()).Should().Equal("string", "object");
        name[0].GetProperty("maxLength").GetInt32().Should().Be(DynamicModules.Application.Dynamic.ReportService.Data.ReportRules.MaxNameLength);

        Keys(defs.GetProperty("field").GetProperty("properties")).Should().Contain(Properties(typeof(DynamicModules.Application.Dynamic.TemplateService.Data.TemplateField)));
        defs.GetProperty("field").GetProperty("properties").GetProperty("excludeFromAi").GetProperty("type").GetString().Should().Be("boolean");
    }

    /// <summary>
    /// schema 裡多語物件（語系鍵是代碼格式的）寫的語系鍵上限都等於伺服器的單一來源 I18nNameRules.MaxLocales（名稱多語設計 §15）。
    /// 通知範本內文（fg6）伺服器沒有這個上限，schema 也不寫，不在這裡檢查。
    /// </summary>
    [Fact]
    public void AppSchema_LocaleKeyCap_EqualsServerMaxLocales()
    {
        var caps = new List<int>();
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                if (e.TryGetProperty("propertyNames", out var names) && names.TryGetProperty("$ref", out var r) && r.GetString() == "#/$defs/localeCode")
                    if (e.TryGetProperty("maxProperties", out var max)) caps.Add(max.GetInt32());
                foreach (var p in e.EnumerateObject()) Walk(p.Value);
            }
            else if (e.ValueKind == JsonValueKind.Array)
                foreach (var x in e.EnumerateArray()) Walk(x);
        }
        Walk(Schema());
        caps.Should().HaveCountGreaterThanOrEqualTo(3).And.OnlyContain(c => c == DynamicModules.Application.Common.I18nNameRules.MaxLocales);
    }

    [Fact]
    public void AppSchema_ManifestKind_ListsAppMasterTemplate() =>
        Schema().GetProperty("$defs").GetProperty("manifest").GetProperty("properties").GetProperty("kind").GetProperty("enum")
            .EnumerateArray().Select(v => v.GetString()).Should().Equal("app", "master", "template");
}
