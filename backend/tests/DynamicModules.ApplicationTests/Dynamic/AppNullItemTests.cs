using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using FluentAssertions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 積木包與範本檔的清單含 null 項目時要回格式錯誤，不能拋例外變 500（#512）。
/// 不逐一列舉清單：拿內建積木包與範本，每一種清單位置各插一個 null 掃過，之後新增的清單自動涵蓋。
/// </summary>
public class AppNullItemTests
{
    private static string AppsDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "apps");
    }

    /// <summary>每一種清單位置（去掉索引後相同的算同一種）取第一個有內容的當代表。</summary>
    private static IEnumerable<(string Shape, JsonArray Array)> Arrays(JsonNode root)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<(string Path, JsonNode? Node)>([("", root)]);
        while (stack.TryPop(out var x))
            switch (x.Node)
            {
                case JsonArray a:
                    if (a.Count > 0 && seen.Add(x.Path)) yield return (x.Path, a);
                    foreach (var item in a) stack.Push((x.Path + "[]", item));
                    break;
                case JsonObject o:
                    foreach (var (key, value) in o) stack.Push(($"{x.Path}.{key}", value));
                    break;
            }
    }

    private static IReadOnlyList<string> ErrorsOf(JsonNode file, IReadOnlyDictionary<string, AppPackageData> masters)
    {
        var parsed = AppJson.Parse(file.ToJsonString());
        if (!parsed.Ok) return parsed.Errors;
        if (parsed.V2 is { } v2) return AppPackageValidator.Validate(v2, masters).Errors;
        var (upgraded, errors) = AppPackageUpgrader.FromTemplate(parsed.V1!, []);
        return upgraded is null ? errors : AppPackageValidator.Validate(upgraded, masters).Errors;
    }

    /// <summary>每種清單插 null 後的結果：null＝有回錯誤，其餘是問題說明。</summary>
    private static List<string> Problems(string name, JsonNode file, IReadOnlyDictionary<string, AppPackageData> masters, HashSet<string> done)
    {
        ErrorsOf(file, masters).Should().BeEmpty($"{name} 原本合法");
        var problems = new List<string>();
        foreach (var (shape, array) in Arrays(file).ToList())
        {
            if (!done.Add(shape)) continue;
            foreach (var index in new[] { 0, array.Count })
            {
                array.Insert(index, null);
                try
                {
                    // 條件的比較值（鍵名 value）收 null，只要求不拋例外；其餘要指出是 null 造成的，
                    // 數字清單在解析 JSON 時就擋下，訊息帶確切位置（Path: $…[索引]）
                    var errors = ErrorsOf(file, masters);
                    if (!shape.EndsWith(".value") && !errors.Any(e => e.Contains("null") || (e.Contains("Path: $") && e.Contains($"[{index}]")))) problems.Add($"{name}{shape}[{index}]: 沒有指出 null（{errors.FirstOrDefault()}）");
                }
                catch (Exception e)
                {
                    problems.Add($"{name}{shape}[{index}]: {e.GetType().Name} {e.StackTrace?.Split('\n')[0].Trim()}");
                }
                array.RemoveAt(index);
            }
        }
        return problems;
    }

    [Fact]
    public void Package_NullItemInAnyList_IsAFormatError()
    {
        var files = Directory.GetFiles(AppsDir(), "*.app.json").Order()
            .ToDictionary(f => Path.GetFileName(f), f => JsonNode.Parse(File.ReadAllText(f))!);
        var masters = files.Values.Select(f => AppJson.Parse(f.ToJsonString()).V2!).Where(p => p.Manifest.IsMaster)
            .ToDictionary(p => p.Manifest.Id);
        var done = new HashSet<string>();
        var problems = files.SelectMany(f => Problems(f.Key, f.Value, masters, done)).ToList();
        done.Count.Should().BeGreaterThan(50, "掃描要真的走到各種清單");
        problems.Should().BeEmpty(string.Join("\n", problems));
    }

    /// <summary>掃 null 要先把套件寫成 JSON；檔案漏寫的欄位不能讓這一步拋例外。</summary>
    [Fact]
    public void Package_MissingRuleCondition_DoesNotThrow()
    {
        var file = JsonNode.Parse(File.ReadAllText(Path.Combine(AppsDir(), "partner.app.json")))!;
        var module = file["modules"]![0]!.AsObject();
        module["rules"] = JsonNode.Parse("""[{ "kind": "required", "targets": [], "options": [], "active": true }]""");
        AppJson.Parse(file.ToJsonString()).Ok.Should().BeTrue("要走到驗證那一步才算數");
        var act = () => ErrorsOf(file, new Dictionary<string, AppPackageData>());
        act.Should().NotThrow();
    }

    /// <summary>掃描不能把只差大小寫的鍵當成重複：欄位代號可以這樣取，舊的 config 也可能這樣寫（#512 審查 M1）。</summary>
    [Theory]
    [InlineData("""{ "unitprice": 1, "unitPrice": 2 }""", false)]
    [InlineData("""{ "unitprice": [1], "unitPrice": [null] }""", true)]
    public void Package_KeysDifferingOnlyInCase_DoNotThrow(string config, bool hasNull)
    {
        var file = JsonNode.Parse(File.ReadAllText(Path.Combine(AppsDir(), "partner.app.json")))!;
        file["modules"]![0]!["blocks"]![0]!["fields"]![0]!["config"]!["extra"] = JsonNode.Parse(config);
        var errors = ErrorsOf(file, new Dictionary<string, AppPackageData>());
        errors.Any(e => e.Contains("extra.unitPrice[0]: 不能是 null")).Should().Be(hasNull, string.Join("；", errors));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Template_NullItemInAnyList_IsAFormatError(int formatVersion)
    {
        var template = JsonNode.Parse($$"""
            { "formatVersion": {{formatVersion}}, "key": "tpl", "name": { "zh-TW": "範本" }, "modules": [
              { "code": "emp", "key": "tpl-emp", "name": { "zh-TW": "員工" }, "kind": "standalone", "titleField": "title",
                "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "fields": [
                  { "code": "title", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } },
                  { "code": "kind", "type": "enum", "label": { "zh-TW": "類別" }, "config": {},
                    "options": [ { "code": "a", "label": { "zh-TW": "甲" } } ] } ] } ],
                "rules": [ { "kind": "optionFilter", "targets": ["field:kind"], "options": ["a"], "active": true,
                  "condition": { "field": "title", "op": "isNotEmpty" } } ],
                "views": [ { "name": { "zh-TW": "全部" }, "columns": ["title"], "sort": [ { "field": "title", "order": "asc" } ], "isDefault": true } ],
                "permissions": [ { "group": "sales", "privileges": { "query": true } } ] } ] }
            """)!;
        var problems = Problems("template", template, new Dictionary<string, AppPackageData>(), []);
        problems.Should().BeEmpty(string.Join("\n", problems));
    }
}
