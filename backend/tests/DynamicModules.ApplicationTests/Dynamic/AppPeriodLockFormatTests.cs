using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.TestSupport;
using FluentAssertions;
using Json.Schema;
using static DynamicModules.TestSupport.PeriodLockTestPackages;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>套件格式 25 的 periodLocks（s3b1，驗收 T-PL19 第 2、3 步）：24 以下帶了整份拒絕（伺服器與 schema 同案），成員只收本積木包的非明細模組與自己的日期欄位。</summary>
public class AppPeriodLockFormatTests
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

    private static string WithLock(Action<JsonObject> change)
    {
        var p = Package();
        change(p["periodLocks"]![0]!.AsObject());
        return p.ToJsonString();
    }

    [Fact]
    public void Format25_ValidLocks_PassBothGates()
    {
        var json = Package().ToJsonString();
        Errors(json).Should().BeEmpty();
        Evaluator.Evaluate(JsonNode.Parse(json)).IsValid.Should().BeTrue();
        AppPackageData.CurrentFormatVersion.Should().BeGreaterThanOrEqualTo(25);   // 本意是格式 25 的 periodLocks 合法，不綁死目前格式號
    }

    [Fact]
    public void TPL19_2_Format24_WithPeriodLocks_IsRejectedByServerAndSchema()
    {
        var json = Package(formatVersion: 24).ToJsonString();
        Errors(json).Should().Contain(e => e.Contains("periodLocks") && e.Contains("formatVersion 25 才支援"));
        Evaluator.Evaluate(JsonNode.Parse(json)).IsValid.Should().BeFalse();
        Errors(Package(formatVersion: 24, locks: "null").ToJsonString()).Should().Contain(e => e.Contains("formatVersion 25 才支援 periodLocks"));
        Errors(Package(formatVersion: 24, locks: null).ToJsonString()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("otherAppModule", "必須是本積木包自己的模組")]
    [InlineData("detailModule", "不能是明細模組")]
    [InlineData("textDateField", "日期或日期時間欄位")]
    [InlineData("otherModuleDateField", "日期或日期時間欄位")]
    [InlineData("unknownState", "不是 doc 狀態流程的狀態")]
    [InlineData("unknownGroup", "群組 boss 不在本積木包的 groups")]
    [InlineData("badCode", "code: 格式錯誤")]
    [InlineData("noName", "name: 必填")]
    public void TPL19_3_BadLock_IsRejected(string change, string expected)
    {
        var json = WithLock(pl =>
        {
            var member = pl["members"]![0]!.AsObject();
            switch (change)
            {
                case "otherAppModule": member["module"] = "crm-customer"; break;
                case "detailModule": member["module"] = "line"; member["dateField"] = "due"; member.Remove("openStates"); break;
                case "textDateField": member["dateField"] = "title"; break;
                case "otherModuleDateField": member["dateField"] = "memoDate"; break;
                case "unknownState": member["openStates"] = new JsonArray("void"); break;
                case "unknownGroup": pl["unlockGroups"] = new JsonArray("boss"); break;
                case "badCode": pl["code"] = "9bad"; break;
                case "noName": pl["name"] = new JsonObject { ["zh-TW"] = " " }; break;
            }
        });
        Errors(json).Should().Contain(e => e.Contains(expected));
    }

    [Fact]
    public void DuplicateCode_IsRejected()
    {
        var p = Package();
        p["periodLocks"]!.AsArray().Add(p["periodLocks"]![0]!.DeepClone());
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("tClose") && e.Contains("重複"));
    }
}
