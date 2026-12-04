using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Upgrade;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Apps;

/// <summary>
/// 更新頁不顯示原始代碼（票 #119）：比對屬性名是後端從套件 record 自動展開的，標籤卻是 ui.json 手寫的；
/// 少一個 <c>apps.upgrade.prop.&lt;名稱&gt;</c>，畫面就直接印出 <c>nodes</c> 這種屬性名。新增屬性或區段沒補四語標籤就失敗。
/// </summary>
public class UpgradeDisplayKeyTests
{
    /// <summary>Extract 先清掉或併進別的屬性、不會出現在畫面的屬性（record.屬性 → 併到哪裡）。</summary>
    private static readonly HashSet<string> Folded = new(StringComparer.Ordinal)
    {
        "AppApprovalFlow.FallbackApprovers", // 併進 approvers
    };

    /// <summary>手工組出來、不是 record 屬性名的比對屬性（見 <see cref="UpgradeItems.Extract"/>）。</summary>
    private static readonly string[] Synthetic = ["rules", "approvers"];

    /// <summary>套件寫法用代號時的欄位設定鍵：屬性是 <c>ParentDefaultFieldId</c>，套件裡是 <c>parentDefaultField</c>。</summary>
    private static readonly Dictionary<string, string> ConfigRenames = new(StringComparer.Ordinal) { ["parentDefaultFieldId"] = "parentDefaultField", ["toleranceFieldId"] = "toleranceField", ["perUnitOfFieldId"] = "perUnitOf" };

    private static IEnumerable<string> PropertyNames()
    {
        var types = typeof(AppPackageData).Assembly.GetTypes()
            .Where(t => t.Namespace?.StartsWith("DynamicModules.Application.Dynamic", StringComparison.Ordinal) == true)
            .GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.First());
        // TemplateRule 整組當一個 rules 屬性比，它自己的屬性不會出現在畫面
        foreach (var name in UpgradeItems.AutoCompared.Where(n => n != "TemplateRule"))
        {
            var skip = UpgradeItems.NotCompared.GetValueOrDefault(name) ?? new Dictionary<string, string>();
            foreach (var p in UpgradeItems.ComparedProperties(types[name]))
                if (!skip.ContainsKey(p.Name) && !Folded.Contains($"{name}.{p.Name}")) yield return JsonNamingPolicy.CamelCase.ConvertName(p.Name);
        }
        // Config 展開成 config.<鍵>，畫面用鍵名查標籤
        foreach (var (_, names) in UpgradeItems.HandCompared)
            foreach (var n in names.Where(n => n != "Config")) yield return JsonNamingPolicy.CamelCase.ConvertName(n);
        foreach (var p in UpgradeItems.ComparedProperties(typeof(FieldConfig)))
        {
            var key = JsonNamingPolicy.CamelCase.ConvertName(p.Name);
            yield return ConfigRenames.GetValueOrDefault(key, key);
        }
        foreach (var n in Synthetic) yield return n;
    }

    private static List<string> Missing(IEnumerable<string> keys) =>
        BuiltinLocaleResources.Ui.OrderBy(l => l.Key, StringComparer.Ordinal)
            .SelectMany(l => keys.Where(k => !l.Value.ContainsKey(k)).Select(k => $"{l.Key} {k}")).ToList();

    [Fact]
    public void EveryComparedProperty_HasALabelInEveryLocale()
    {
        var names = PropertyNames().Distinct().Order(StringComparer.Ordinal).ToList();
        names.Should().Contain(["stages", "groups", "body", "approvers", "maxLength"], "防反射清單失效");

        Missing(names.Select(n => $"apps.upgrade.prop.{n}").ToList()).Should().BeEmpty("缺標籤時更新頁直接顯示屬性名");
    }

    /// <summary>內建套件實際展開出來的屬性名與區段：反射清單漏掉的寫法（例如欄位設定的套件專用鍵）在這裡抓。</summary>
    [Fact]
    public void BuiltinPackages_ExtractedSectionsAndProperties_HaveLabels()
    {
        var dir = Path.Combine(Common.BuiltinServerTextTests.RepoRoot(), "backend", "apps");
        var files = Directory.GetFiles(dir, "*.app.json");
        files.Should().NotBeEmpty();

        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var package = JsonSerializer.Deserialize<AppPackageData>(File.ReadAllText(file),
                Application.Dynamic.TemplateService.TemplateJson.Options)!;
            var ids = new Dictionary<string, long>(StringComparer.Ordinal);
            var items = UpgradeItems.Extract(package, code => ids.TryGetValue(code, out var id) ? id : ids[code] = ids.Count + 1, _ => true);
            items.Should().NotBeEmpty(file);
            foreach (var item in items.Values)
            {
                keys.Add($"apps.upgrade.section.{item.Section}");
                foreach (var prop in item.Props.Keys)
                {
                    var name = prop.Split('|')[0];
                    keys.Add($"apps.upgrade.prop.{(name.StartsWith("config.", StringComparison.Ordinal) ? name["config.".Length..] : name)}");
                }
            }
        }

        Missing(keys.ToList()).Should().BeEmpty("缺標籤時更新頁直接顯示屬性名或區段代碼");
    }
}
