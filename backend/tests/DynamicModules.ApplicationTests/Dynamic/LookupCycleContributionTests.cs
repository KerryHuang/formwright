using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>貢獻到可擴充主檔的欄位也要擋查表循環（#502）：依目標主檔分組，同一個主檔上貢獻的取值查表欄位不能互讀成環。</summary>
public class LookupCycleContributionTests
{
    private static string Package(string aEq, string bEq) => $$"""
        {
          "format": "formwright-app", "formatVersion": 28,
          "manifest": { "id": "t502-contrib", "version": "1.0.0", "name": { "zh-TW": "貢獻查表" },
            "requires": { "masters": [ { "id": "partner", "modules": ["partner"] } ] } },
          "groups": [],
          "modules": [
            { "code": "src", "key": "t502c-src", "name": { "zh-TW": "對照" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "key", "type": "text", "label": { "zh-TW": "鍵" }, "config": {} },
                { "code": "val", "type": "text", "label": { "zh-TW": "值" }, "config": {} }
              ] } ], "permissions": [] }
          ],
          "contributions": [ { "master": "partner", "module": "partner", "block": { "code": "ext", "name": { "zh-TW": "擴充" } },
            "fields": [
              { "code": "a", "type": "text", "label": { "zh-TW": "甲" },
                "config": { "lookup": { "module": "src", "match": [ { "field": "src.key", "eq": "{{aEq}}" } ], "value": "src.val" } } },
              { "code": "b", "type": "text", "label": { "zh-TW": "乙" },
                "config": { "lookup": { "module": "src", "match": [ { "field": "src.key", "eq": "{{bEq}}" } ], "value": "src.val" } } }
            ] } ]
        }
        """;

    private static List<string> Errors(string json)
    {
        var parsed = AppJson.Parse(json);
        if (parsed.Errors.Count > 0) return parsed.Errors.ToList();
        return AppPackageValidator.Validate(parsed.V2!).Errors.ToList();
    }

    [Fact]
    public void TwoContributedFieldsReadingEachOther_Rejected() =>
        Errors(Package("b", "a")).Should().Contain(e => e.Contains("partner/partner") && e.Contains("形成循環"));

    [Fact]
    public void ContributedFieldsWithoutCycle_NotFlagged() =>
        Errors(Package("name", "a")).Should().NotContain(e => e.Contains("形成循環"));
}
