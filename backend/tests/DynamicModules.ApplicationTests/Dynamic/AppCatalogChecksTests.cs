using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>內建套件的目錄層靜態檢查：跨套件事件循環、夥伴欄位對帳（虛構的兩個套件 ping、pong）。</summary>
public class AppCatalogChecksTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("catalog-checks-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Integration(string id, string module, string partner, string partnerModule, string partnerField) => $$"""
        [ { "code": "link", "name": { "zh-TW": "連動" }, "with": [ { "id": "{{partner}}", "modules": [ "{{partnerModule}}" ] } ], "onPartnerClosed": "skip",
            "events": [ { "code": "{{id}}-copy", "name": { "zh-TW": "複製" }, "active": true, "source": "{{module}}",
              "trigger": { "on": "create" }, "when": null,
              "effects": [ { "code": "copy", "kind": "create", "target": "{{partner}}/{{partnerModule}}",
                "set": [ { "to": "{{partner}}/{{partnerModule}}.{{partnerField}}", "from": { "side": "header", "field": "{{module}}.name" } } ] } ] } ] } ]
        """;

    private static string Package(string id, string module, string integrations = "[]") => $$"""
        {
          "format": "formwright-app", "formatVersion": 5,
          "manifest": { "id": "{{id}}", "version": "1.0.0", "name": { "zh-TW": "{{id}}" } },
          "modules": [ { "code": "{{module}}", "key": "{{id}}-{{module}}", "name": { "zh-TW": "{{module}}" }, "kind": "standalone", "titleField": "name",
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
              { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } } ] } ] } ],
          "integrations": {{integrations}}
        }
        """;

    private void Write(string name, string json) => File.WriteAllText(Path.Combine(_dir, $"{name}.app.json"), json);

    private string LoadError()
    {
        var act = () => AppCatalog.Load(_dir);
        return act.Should().Throw<InvalidOperationException>().Which.Message;
    }

    private static string TemplatePackage(string id) => $$"""
        {
          "format": "formwright-app", "formatVersion": 8,
          "manifest": { "id": "{{id}}", "kind": "template", "version": "1.0.0", "name": { "zh-TW": "{{id}}" } },
          "modules": [ { "code": "alpha", "key": "{{id}}-alpha", "name": { "zh-TW": "alpha" }, "kind": "standalone", "titleField": "name",
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
              { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } } ] } ] } ]
        }
        """;

    /// <summary>s4p D-56：計畫引用夥伴沒有餘額的模組，啟動時就要擋（單一套件的驗證看不到夥伴的帳）。</summary>
    [Fact]
    public void PlanReadingPartnerModuleWithoutBalance_RefusesStartup_D56()
    {
        foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json")) File.Copy(file, Path.Combine(_dir, Path.GetFileName(file)));
        AppCatalog.Load(_dir);
        var path = Path.Combine(_dir, "purchase.app.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("inventory/move", "inventory/reserve"));

        LoadError().Should().Contain("purchase 的計畫 pur-reorder 引用了 inventory 沒有餘額的模組：inventory/reserve");
    }

    /// <summary>計畫的處理結果只靠選項文字說明：內建套件缺一種語系就不能啟動（匯入的只要繁中，客戶改過選項文字的匯出檔才匯得回去）。</summary>
    [Fact]
    public void PlanResultLabelMissingALocale_RefusesStartup()
    {
        foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json")) File.Copy(file, Path.Combine(_dir, Path.GetFileName(file)));
        var path = Path.Combine(_dir, "purchase.app.json");
        var p = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        var option = p["modules"]!.AsArray().Single(m => (string?)m!["code"] == "reorder-line")!["blocks"]!.AsArray().SelectMany(x => x!["fields"]!.AsArray())
            .Single(f => (string?)f!["code"] == "result")!["options"]![0]!;
        option["label"]!.AsObject().Remove("vi");
        File.WriteAllText(path, p.ToJsonString());

        LoadError().Should().Contain($"purchase 的計畫 pur-reorder 的結果文字 reorder-line.result.{option["code"]} 缺少語系 vi");
        AppPackageValidator.Validate(System.Text.Json.JsonSerializer.Deserialize<DynamicModules.Application.Dynamic.AppService.Data.AppPackageData>(p.ToJsonString(), DynamicModules.Application.Dynamic.TemplateService.TemplateJson.Options)!)
            .Errors.Should().BeEmpty();
    }

    [Fact]
    public void BuiltInRequiringATemplate_RefusesStartup_TP10()
    {
        Write("tpl-x", TemplatePackage("tpl-x"));
        Write("app-d", Package("app-d", "beta").Replace("\"version\": \"1.0.0\",",
            "\"version\": \"1.0.0\", \"requires\": { \"apps\": [ { \"id\": \"tpl-x\", \"modules\": [\"alpha\"] } ] },"));

        LoadError().Should().Contain("是範本，不能被其他積木包依賴");
    }

    [Fact]
    public void OriginalOf_IsTheFileTextWithoutTheBom()
    {
        // 升級基準存的原文（套件更新設計 §5.2）；File.ReadAllText 會吃掉 BOM，所以直接比位元組
        var body = System.Text.Encoding.UTF8.GetBytes(Package("ping", "alpha"));
        File.WriteAllBytes(Path.Combine(_dir, "ping.app.json"), [.. System.Text.Encoding.UTF8.GetPreamble(), .. body]);

        var original = AppCatalog.Load(_dir).OriginalOf("ping")!;
        original[0].Should().NotBe('\uFEFF');
        System.Text.Encoding.UTF8.GetBytes(original).Should().Equal(body);
        AppCatalog.Load(_dir).OriginalOf("pong").Should().BeNull();
    }

    [Fact]
    public void TwoIntegrations_ThatTogetherFormACycle_RefuseStartup()
    {
        Write("ping", Package("ping", "alpha", Integration("ping", "alpha", "pong", "bravo", "name")));
        Write("pong", Package("pong", "bravo", Integration("pong", "bravo", "ping", "alpha", "name")));

        LoadError().Should().Contain("連動事件形成循環").And.Contain("ping:ping-copy").And.Contain("pong:pong-copy");
    }

    [Fact]
    public void TwoIntegrations_WithoutACycle_Load()
    {
        Write("ping", Package("ping", "alpha", Integration("ping", "alpha", "pong", "bravo", "name")));
        Write("pong", Package("pong", "bravo"));

        AppCatalog.Load(_dir).BuiltIns.Should().HaveCount(2);
    }

    [Fact]
    public void APartnerFieldThatDoesNotExist_RefusesStartup()
    {
        Write("ping", Package("ping", "alpha", Integration("ping", "alpha", "pong", "bravo", "typo")));
        Write("pong", Package("pong", "bravo"));

        LoadError().Should().Contain("pong 沒有的欄位").And.Contain("pong/bravo.typo");
    }

    /// <summary>pong 的 bravo 模組多一個下拉欄位 kind（選項 out）。</summary>
    private static string PongWithKind() => $$"""
        {
          "format": "formwright-app", "formatVersion": 5,
          "manifest": { "id": "pong", "version": "1.0.0", "name": { "zh-TW": "pong" } },
          "modules": [ { "code": "bravo", "key": "pong-bravo", "name": { "zh-TW": "bravo" }, "kind": "standalone", "titleField": "name",
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
              { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
              { "code": "kind", "type": "enum", "label": { "zh-TW": "kind" }, "options": [ { "code": "out", "label": { "zh-TW": "出" }, "color": null } ], "config": {} } ] } ] } ],
          "integrations": []
        }
        """;

    private static string PingLinking(string withModules = "\"bravo\"", string kindConst = "opt_out", string refKey = "bravo") => $$"""
        [ { "code": "link", "name": { "zh-TW": "連動" }, "with": [ { "id": "pong", "modules": [ {{withModules}} ] } ], "onPartnerClosed": "skip",
            "fields": [ { "module": "alpha", "block": "main", "code": "peer", "type": "reference", "label": { "zh-TW": "對方" },
              "config": { "refTarget": { "kind": "module", "key": "{{refKey}}", "app": "pong" } } } ],
            "events": [ { "code": "ping-copy", "name": { "zh-TW": "複製" }, "active": true, "source": "alpha",
              "trigger": { "on": "create" }, "when": null,
              "effects": [ { "code": "copy", "kind": "create", "target": "pong/bravo",
                "set": [ { "to": "pong/bravo.name", "from": { "side": "header", "field": "alpha.name" } },
                         { "to": "pong/bravo.kind", "const": "{{kindConst}}" } ] } ] } ] } ]
        """;

    [Fact]
    public void PartnerOptionConstsModulesAndRefTargets_ThatExist_Load()
    {
        Write("ping", Package("ping", "alpha", PingLinking()));
        Write("pong", PongWithKind());

        AppCatalog.Load(_dir).BuiltIns.Should().HaveCount(2);
    }

    [Fact]
    public void APartnerOptionConstWithATypo_RefusesStartup()
    {
        Write("ping", Package("ping", "alpha", PingLinking(kindConst: "opt_outt")));
        Write("pong", PongWithKind());

        LoadError().Should().Contain("pong 沒有的選項").And.Contain("opt_outt");
    }

    [Fact]
    public void AWithModuleThatThePartnerDoesNotHave_RefusesStartup()
    {
        Write("ping", Package("ping", "alpha", PingLinking(withModules: "\"bravo\", \"ghost\"")));
        Write("pong", PongWithKind());

        LoadError().Should().Contain("pong 沒有的模組").And.Contain("pong/ghost");
    }

    [Fact]
    public void ARefTargetToAModuleThatThePartnerDoesNotHave_RefusesStartup()
    {
        // 結構層要求 refTarget 的模組列在 with，所以 with 也一併寫錯；目錄層兩處都要指出
        Write("ping", Package("ping", "alpha", PingLinking(withModules: "\"bravo\", \"ghost\"", refKey: "ghost")));
        Write("pong", PongWithKind());

        LoadError().Should().Contain("alpha.peer 參照了 pong 沒有的模組：pong/ghost");
    }

    [Fact]
    public void APartnerThatIsNotInTheCatalog_IsLeftForInstallTime()
    {
        Write("ping", Package("ping", "alpha", Integration("ping", "alpha", "pong", "bravo", "typo")));

        AppCatalog.Load(_dir).BuiltIns.Should().HaveCount(1);
    }

    [Fact]
    public void RealBuiltInDirectory_Loads_AndHasTheTemplates()
    {
        string? apps = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null && apps is null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) apps = Path.Combine(dir.FullName, "apps");

        var catalog = AppCatalog.Load(apps!);

        catalog.BuiltIns.Where(p => p.Manifest.IsTemplate).Select(p => p.Manifest.Id).Should().BeEquivalentTo(["design-case", "event-registration"], "pb4 品質檢驗範本併入品質管理積木包，設計案從客戶開發移出成範本");
    }
}
