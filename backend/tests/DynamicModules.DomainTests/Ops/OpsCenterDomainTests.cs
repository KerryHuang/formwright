using System.Text.Json;
using DynamicModules.Domain.Ops;
using FluentAssertions;
using Xunit;

namespace DynamicModules.DomainTests.Ops;

/// <summary>O3 o3b 的純函式：版本比較（§8.2）、事件的產品呼叫框（§12.3）、HMAC 簽章向量（O3-AC33、O3-T4）。</summary>
public class OpsCenterDomainTests
{
    [Theory]
    [InlineData("1.2.1", "1.2.0", 1)]
    [InlineData("1.3.0", "1.2.9", 1)]
    [InlineData("2.0.0", "1.99.99", 1)]
    [InlineData("1.10.0", "1.9.0", 1)]          // 數字逐段比，不是字串比
    [InlineData("1.2.0", "1.2.0", 0)]
    [InlineData("1.2.0", "1.2.0-rc.1", 1)]      // 正式版大於同號預發版
    [InlineData("1.2.0-rc.2", "1.2.0-rc.1", 1)]
    [InlineData("1.2.0-rc.10", "1.2.0-rc.9", 1)] // 預發版的數字段比數值
    [InlineData("1.2.0.beta", "1.2.0.alpha", 1)]
    [InlineData("1.2.0-rc.1.1", "1.2.0-rc.1", 1)] // 段數多的較大
    public void SemanticVersion_Compare(string a, string b, int expected)
    {
        SemanticVersion.TryParse(a, out var x).Should().BeTrue();
        SemanticVersion.TryParse(b, out var y).Should().BeTrue();
        Math.Sign(x.CompareTo(y)).Should().Be(expected);
        Math.Sign(y.CompareTo(x)).Should().Be(-expected);
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("1.2")]
    [InlineData("v1.2.0")]
    [InlineData("1.2.0 ")]
    [InlineData("1.2.0\n")]
    [InlineData("1234567890.0.0")]
    public void SemanticVersion_Invalid_False(string? text) => SemanticVersion.TryParse(text, out _).Should().BeFalse();

    [Fact]
    public void ProductFrames_OnlyProductPrefix_FirstThree()
    {
        ErrorFingerprint.ProductFrames(["Microsoft.AspNetCore.X.Y", "DynamicModules.A.B", "System.Linq.C", "DynamicModules.C.D",
            "DynamicModules.E.F", "DynamicModules.G.H"]).Should().Equal("DynamicModules.A.B", "DynamicModules.C.D", "DynamicModules.E.F");
        ErrorFingerprint.ProductFrames(["System.X"]).Should().BeEmpty();
    }

    [Fact]
    public void ForServer_UsesSameFramesAsProductFrames()
    {
        string[] frames = ["Microsoft.X", "DynamicModules.A.B", "DynamicModules.C.D"];
        ErrorFingerprint.ForServer("E", "m", frames, null).Should().Be(ErrorFingerprint.ForServer("E", "m", ErrorFingerprint.ProductFrames(frames), null));
    }

    public static IEnumerable<object[]> HmacCases() =>
        Shared("hmac-cases.json").GetProperty("cases").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()!, c });

    [Theory]
    [MemberData(nameof(HmacCases))]
    public void Hmac_SharedVectors(string name, JsonElement c)
    {
        var body = c.GetProperty("body").GetString()!;
        OpsCenterSignature.BodySha256(body).Should().Be(c.GetProperty("bodySha256").GetString(), name);
        var canonical = OpsCenterSignature.Canonical(c.GetProperty("keyId").GetString()!, c.GetProperty("timestamp").GetInt64(),
            c.GetProperty("method").GetString()!, c.GetProperty("path").GetString()!, body);
        canonical.Should().Be(c.GetProperty("canonical").GetString(), name);
        OpsCenterSignature.Sign(OpsCenterSignature.KeyFromBase64Url(c.GetProperty("key").GetString()!), canonical)
            .Should().Be(c.GetProperty("signature").GetString(), name);
    }

    [Fact]
    public void Hmac_HasVectors() => HmacCases().Should().NotBeEmpty();

    internal static JsonElement Shared(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "shared", "ops-center", file))) dir = dir.Parent;
        if (dir is null) throw new FileNotFoundException($"找不到 shared/ops-center/{file}");
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.FullName, "shared", "ops-center", file))).RootElement.Clone();
    }

    private static readonly IReadOnlySet<string> BuiltAssets =
        new HashSet<string>(["RecordForm-BxY12abc.js", "index-AbCdEf12.js", "ListPage-Zz9Yy8Xx.js", "app-AbCdEf12.js"]);

    /// <summary>
    /// 審查 M1（r2）：事件存的前端呼叫框只收同站、路徑恰好是 /assets/&lt;檔名&gt;、檔名在建置產出清單裡的框，
    /// 存成「?@去掉雜湊的檔名」（函式名稱不收）；清單外的同站檔名、多一層目錄、帶查詢字串或片段、外站、擴充套件一律不收。
    /// </summary>
    [Theory]
    [InlineData("at onSave (https://erp.example.test/assets/RecordForm-BxY12abc.js:1:2)", "erp.example.test", "?@RecordForm.js")]
    [InlineData("at https://erp.example.test:8443/assets/index-AbCdEf12.js:3:4", "erp.example.test:8443", "?@index.js")]
    [InlineData("render@https://erp.example.test/assets/ListPage-Zz9Yy8Xx.js:5:6", "ERP.example.test", "?@ListPage.js")]
    [InlineData("at alice@example.org (https://erp.example.test/assets/app-AbCdEf12.js:1:2)", "erp.example.test", "?@app.js")]
    [InlineData("at f (https://erp.example.test/assets/alice-payroll.js:1:2)", "erp.example.test", null)]
    [InlineData("at f (https://erp.example.test/customer/assets/RecordForm-BxY12abc.js:1:2)", "erp.example.test", null)]
    [InlineData("at f (https://erp.example.test/app/assets/index-AbCdEf12.js:1:2)", "erp.example.test", null)]
    [InlineData("at f (https://erp.example.test/assets/x/RecordForm-BxY12abc.js:1:2)", "erp.example.test", null)]
    [InlineData("at f (https://erp.example.test/assets/RecordForm-BxY12abc.js?alice=1:1:2)", "erp.example.test", null)]
    [InlineData("at f (https://erp.example.test/assets/RecordForm-BxY12abc.js#alice:1:2)", "erp.example.test", null)]
    [InlineData("at f (https://example.invalid/alice@example.org:1:2)", "erp.example.test", null)]
    [InlineData("at f (https://other.example.test/assets/app-AbCdEf12.js:1:2)", "erp.example.test", null)]
    [InlineData("at f (https://erp.example.test/src/pages/Secret.vue:1:2)", "erp.example.test", null)]
    [InlineData("at f (chrome-extension://abc/assets/app-AbCdEf12.js:1:2)", "abc", null)]
    [InlineData("at f (https://erp.example.test/assets/app-AbCdEf12.js:1:2)", null, null)]
    public void ProductClientFrames_OnlyBuiltAssets_M1(string stack, string? host, string? expected)
    {
        var frames = ErrorFingerprint.ProductClientFrames("TypeError: x\n    " + stack, host, BuiltAssets);
        if (expected is null) frames.Should().BeEmpty();
        else frames.Should().Equal(expected);
    }

    /// <summary>審查 M1（r2）：沒有可信的資產清單（開發模式、讀不到建置產物）時一律不收（fail closed）。</summary>
    [Fact]
    public void ProductClientFrames_NoAssetList_Empty_M1() =>
        ErrorFingerprint.ProductClientFrames("TypeError: x\n    at f (https://erp.example.test/assets/app-AbCdEf12.js:1:2)",
            "erp.example.test", new HashSet<string>()).Should().BeEmpty();
}
