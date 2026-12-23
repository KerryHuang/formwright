using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using FluentAssertions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 積木包與範本檔的格式錯誤要回錯誤訊息，不能拋例外變 500（#551）。
/// 不逐一列舉：每一種位置（去掉索引後相同的算同一種）各自拿掉、換成別的型別、清單重複第一項，之後新增的屬性自動涵蓋。
/// </summary>
public class AppMalformedFileTests
{
    private const string Template = """
        { "formatVersion": 1, "key": "tpl", "name": { "zh-TW": "範本" }, "modules": [
          { "code": "emp", "key": "tpl-emp", "name": { "zh-TW": "員工" }, "kind": "standalone", "titleField": "title",
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "fields": [
              { "code": "title", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } },
              { "code": "boss", "type": "reference", "label": { "zh-TW": "主管" }, "config": { "refTarget": { "kind": "module", "key": "emp" } } },
              { "code": "kind", "type": "enum", "label": { "zh-TW": "類別" }, "config": {},
                "options": [ { "code": "a", "label": { "zh-TW": "甲" } } ] } ] } ],
            "rules": [ { "kind": "optionFilter", "targets": ["field:kind"], "options": ["a"], "active": true,
              "condition": { "field": "title", "op": "isNotEmpty" } } ],
            "views": [ { "name": { "zh-TW": "全部" }, "columns": ["title"], "sort": [ { "field": "title", "order": "asc" } ], "isDefault": true } ],
            "permissions": [ { "group": "sales", "privileges": { "query": true } } ] } ] }
        """;

    private static readonly Dictionary<string, AppPackageData> NoMasters = [];

    /// <summary>換上的內容；null 是「拿掉」。</summary>
    private static readonly string?[] Replacements = [null, "null", "7", "true", "\"?\"", "{}", "[]"];

    private static string AppsDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "apps");
    }

    private static IReadOnlyList<string> ErrorsOf(string file, IReadOnlyDictionary<string, AppPackageData> masters)
    {
        var parsed = AppJson.Parse(file);
        if (!parsed.Ok) return parsed.Errors;
        if (parsed.V2 is { } v2) return AppPackageValidator.Validate(v2, masters).Errors;
        var (upgraded, errors) = AppPackageUpgrader.FromTemplate(parsed.V1!, []);
        return upgraded is null ? errors : AppPackageValidator.Validate(upgraded, masters).Errors;
    }

    /// <summary>每一種位置改壞一次的檔案。</summary>
    private static IEnumerable<(string What, string File)> Broken(JsonNode root, HashSet<string> done)
    {
        var stack = new Stack<(string Path, JsonNode Node)>([("", root)]);
        while (stack.TryPop(out var x))
            switch (x.Node)
            {
                case JsonObject o:
                    foreach (var key in o.Select(p => p.Key).ToList())
                    {
                        var (path, value) = ($"{x.Path}.{key}", o[key]);
                        if (done.Add(path))
                        {
                            foreach (var with in Replacements)
                            {
                                if (with is null) o.Remove(key);
                                else o[key] = JsonNode.Parse(with);
                                yield return ($"{path} → {with ?? "拿掉"}", root.ToJsonString());
                                o[key] = value;
                            }
                        }
                        if (value is not null) stack.Push((path, value));
                    }
                    break;
                case JsonArray { Count: > 0 } a:
                    if (done.Add(x.Path + "[]"))
                    {
                        a.Add(a[0]?.DeepClone());
                        yield return ($"{x.Path} 重複第一項", root.ToJsonString());
                        a.RemoveAt(a.Count - 1);
                    }
                    foreach (var item in a.OfType<JsonNode>()) stack.Push((x.Path + "[]", item));
                    break;
            }
    }

    private static List<string> Thrown(IEnumerable<(string What, string File)> files, IReadOnlyDictionary<string, AppPackageData> masters)
    {
        var problems = new ConcurrentBag<string>();
        Parallel.ForEach(files, x =>
        {
            try
            {
                ErrorsOf(x.File, masters);
            }
            catch (Exception e)
            {
                var at = e.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("DynamicModules."))?.Trim();
                problems.Add($"{x.What}: {e.GetType().Name} {at}");
            }
        });
        return [.. problems.Order(StringComparer.Ordinal)];
    }

    [Fact]
    public void Package_AnyMalformedValue_DoesNotThrow()
    {
        // 由小到大：同一種位置拿最小的檔案當代表，掃描才快
        var files = Directory.GetFiles(AppsDir(), "*.app.json").OrderBy(f => new FileInfo(f).Length).Select(f => JsonNode.Parse(File.ReadAllText(f))!).ToList();
        foreach (var f in files.Skip(1)) KeepOnlyChinese(f);
        var masters = files.Select(f => AppJson.Parse(f.ToJsonString()).V2!).Where(p => p.Manifest.IsMaster).ToDictionary(p => p.Manifest.Id);
        var done = new HashSet<string>();
        var problems = Thrown(files.SelectMany(f => Broken(f, done)), masters);
        done.Count.Should().BeGreaterThan(300, "掃描要真的走到各種位置");
        problems.Should().BeEmpty(string.Join("\n", problems));
    }

    /// <summary>其他語系的文字佔檔案一大半，最小的檔案掃過就夠，其餘拿掉省時間。</summary>
    private static void KeepOnlyChinese(JsonNode? node)
    {
        if (node is JsonArray a) foreach (var item in a) KeepOnlyChinese(item);
        if (node is not JsonObject o) return;
        if (o.ContainsKey("zh-TW")) foreach (var key in o.Select(p => p.Key).Where(k => k != "zh-TW").ToList()) o.Remove(key);
        foreach (var (_, value) in o) KeepOnlyChinese(value);
    }

    /// <summary>指出是哪裡錯，不是默默收下（掃描只要求不拋例外）。</summary>
    [Theory]
    [InlineData("modules[0].code", null, "modules[0].code: 缺少代號")]
    [InlineData("modules[0].blocks[0].fields[0].code", null, "fields[0].code: 缺少代號")]
    [InlineData("modules[0].permissions[0].group", null, "permissions[0]: 缺少 group")]
    [InlineData("modules[0].blocks[0].fields[1].config.refTarget.key", "7", "emp.boss: 目標模組")]
    [InlineData("modules[0].blocks[0].fields[1].config.refTarget.kind", "7", "emp.boss: refTarget.kind")]
    public void Template_ReportsWhere(string path, string? with, string expected)
    {
        var file = JsonNode.Parse(Template)!;
        Put(file, path, with);
        ErrorsOf(file.ToJsonString(), NoMasters).Should().Contain(e => e.Contains(expected));
    }

    [Theory]
    [InlineData("modules", "emp: 模組代號重複")]
    [InlineData("modules[0].blocks[0].fields", "emp.title: 欄位代號重複")]
    public void Template_DuplicateCodes_ReportWhichOne(string path, string expected)
    {
        var file = JsonNode.Parse(Template)!;
        var list = (JsonArray)At(file, path)!;
        list.Add(list[0]!.DeepClone());
        ErrorsOf(file.ToJsonString(), NoMasters).Should().Contain(expected);
    }

    /// <summary>內建積木包第一個有這個位置的地方改壞，要回指得出原因的錯誤。</summary>
    [Theory]
    [InlineData("inventory", ".modules[].blocks[].fields[].config.lookup.baseline.value", "[null]", "baseline.value 要是單一值或文字清單")]
    [InlineData("inventory", ".modules[].blocks[].fields[].config.lookup.baseline.value", "{}", "baseline.value 要是單一值或文字清單")]
    [InlineData("inventory", ".ledgers[].balance.exclude[].eq", null, "缺少 eq")]
    [InlineData("inventory", ".workflows[].module", null, "workflows[0].module: 缺少模組代號")]
    [InlineData("inventory", ".checks[].message.zh-TW", "null", "語系 zh-TW 的文字不能是空值")]
    [InlineData("inventory", ".reports[].definition.mainModule", null, "reports[")]
    [InlineData("inventory", ".integrations[].events[].effects[].eachWhere[].field", null, "沒有的欄位")]
    public void Package_ReportsWhere(string app, string shape, string? with, string expected)
    {
        var all = Directory.GetFiles(AppsDir(), "*.app.json").ToDictionary(f => Path.GetFileName(f).Split('.')[0], File.ReadAllText);
        var masters = all.Values.Select(f => AppJson.Parse(f).V2!).Where(p => p.Manifest.IsMaster).ToDictionary(p => p.Manifest.Id);
        // 指定的積木包沒有這個位置就找第一個有的
        foreach (var text in all.OrderByDescending(x => x.Key == app).Select(x => x.Value))
        {
            var file = JsonNode.Parse(text)!;
            if (Holder(file, shape.TrimStart('.').Split('.')) is not { } holder) continue;
            var key = shape[(shape.LastIndexOf('.') + 1)..];
            if (with is null) holder.Remove(key);
            else holder[key] = JsonNode.Parse(with);
            var errors = ErrorsOf(file.ToJsonString(), masters);
            errors.Should().Contain(e => e.Contains(expected), string.Join("\n", errors));
            return;
        }
        Assert.Fail($"沒有積木包有 {shape}");
    }

    /// <summary>第一個含有最後一段鍵的物件。</summary>
    private static JsonObject? Holder(JsonNode? node, string[] path)
    {
        if (node is not JsonObject o) return null;
        var list = path[0].EndsWith("[]");
        var key = list ? path[0][..^2] : path[0];
        if (!o.TryGetPropertyValue(key, out var next)) return null;
        if (path.Length == 1) return o;
        return list ? (next as JsonArray)?.Select(x => Holder(x, path[1..])).FirstOrDefault(x => x is not null) : Holder(next, path[1..]);
    }

    private static JsonNode? At(JsonNode root, string path) =>
        path.Replace("[", ".[").Split('.').Aggregate((JsonNode?)root, (n, s) => s[0] == '[' ? n![int.Parse(s[1..^1])] : n![s]);

    private static void Put(JsonNode root, string path, string? with)
    {
        var dot = path.LastIndexOf('.');
        var holder = (JsonObject)At(root, path[..dot])!;
        if (with is null) holder.Remove(path[(dot + 1)..]);
        else holder[path[(dot + 1)..]] = JsonNode.Parse(with);
    }

    [Fact]
    public void Template_AnyMalformedValue_DoesNotThrow()
    {
        ErrorsOf(Template, NoMasters).Should().BeEmpty("範本原本合法");
        var problems = Thrown(Broken(JsonNode.Parse(Template)!, []), NoMasters);
        problems.Should().BeEmpty(string.Join("\n", problems));
    }
}
