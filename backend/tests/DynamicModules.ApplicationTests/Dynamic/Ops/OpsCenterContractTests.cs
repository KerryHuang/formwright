using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.OpsService.Center;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using FluentAssertions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic.Ops;

/// <summary>
/// 維運中心契約（O3-AC22、O3-AC33）：<c>shared/ops-center/cases/</c> 的合法與不合法案例在產品端的 schema 驗證結果要和維運中心一致；
/// 匿名回報的組裝只放白名單欄位（O3-AC20 的組裝部分；送出流程在 WebAPI 的 <c>OpsCenterTelemetryTests</c>）。
/// </summary>
public class OpsCenterContractTests
{
    public static IEnumerable<object[]> TelemetryValid() => Cases("telemetry.json", null, "valid");
    public static IEnumerable<object[]> TelemetryInvalid() => Cases("telemetry.json", null, "invalid");
    public static IEnumerable<object[]> ReleasesValid() => Cases("releases.json", "releases", "valid");
    public static IEnumerable<object[]> ReleasesInvalid() => Cases("releases.json", "releases", "invalid");
    public static IEnumerable<object[]> PushValid() => Cases("push.json", null, "valid");
    public static IEnumerable<object[]> PushInvalid() =>
        CaseElements("push.json", null, "invalid").Select(c => new object[]
        {
            c.GetProperty("name").GetString()!, c.GetProperty("body").GetRawText(), c.GetProperty("path").GetString()!,
        });
    public static IEnumerable<object[]> PushV2Valid() => Cases("push.v2.json", null, "valid");

    /// <summary>v2 不合法案例：名稱、body、預期路徑（schema 與語意錯誤兩端路徑都必須完全相同）。</summary>
    public static IEnumerable<object[]> PushV2Invalid() =>
        CaseElements("push.v2.json", null, "invalid").Select(c => new object[]
        {
            c.GetProperty("name").GetString()!, c.GetProperty("body").GetRawText(), c.GetProperty("path").GetString()!,
        });

    /// <summary>O3D-AC12：v2 合法案例（完整證明、空系統、兩種非完整狀態、未結與結案同指紋）通過。</summary>
    [Theory]
    [MemberData(nameof(PushV2Valid))]
    public void PushV2_ValidCases_Pass(string name, string body) =>
        OpsCenterSchemas.PushError(body).Should().BeNull(name);

    /// <summary>O3D-AC9：v2 不合法案例兩端都擋下，回和維運中心相同的路徑；schema 錯誤（含缺欄位、整個 absenceProof 缺席）也一樣（r2 必修 2）。</summary>
    [Theory]
    [MemberData(nameof(PushV2Invalid))]
    public void PushV2_InvalidCases_Rejected_SamePath(string name, string body, string path) =>
        OpsCenterSchemas.PushError(body).Should().Be(path, name);

    /// <summary>O3D-AC4：v1 合法推送照舊通過（升級後的驗證器不因 v2 的必填欄位拒收舊格式）。</summary>
    [Theory]
    [MemberData(nameof(PushValid))]
    public void PushV1_ValidCases_StillPass(string name, string body) =>
        OpsCenterSchemas.PushError(body).Should().BeNull(name);

    /// <summary>
    /// o3d §5.1、O3D-AC12：證明指紋技術上界由共用 limits 推導，和 v2 schema 兩個陣列的 maxItems、政策的上限都一致；出廠 1000、下限 1、只在雲端版。
    /// 兩份各自沒超、合計超過技術上界也擋。
    /// </summary>
    [Fact]
    public void ProofBound_DerivedFromLimits_MatchesSchemaAndPolicy()
    {
        var limits = JsonNode.Parse(File.ReadAllText(SharedPath("limits.json")))!;
        var derived = (limits["pushMaxBytes"]!.GetValue<int>() - limits["pushByteMargin"]!.GetValue<int>()) / limits["proofFingerprintBytes"]!.GetValue<int>();
        OpsCenterSchemas.PushProofMaxFingerprints.Should().Be(derived);
        PushSnapshot.ByteMargin.Should().Be(limits["pushByteMargin"]!.GetValue<int>());
        var proof = JsonNode.Parse(File.ReadAllText(SharedPath("push.v2.schema.json")))!["properties"]!["absenceProof"]!["properties"]!;
        proof["omittedOpenFingerprints"]!["maxItems"]!.GetValue<int>().Should().Be(derived);
        proof["pendingResolvedFingerprints"]!["maxItems"]!.GetValue<int>().Should().Be(derived);
        var policy = PolicyCatalog.OpsCenterPushProofMaxFingerprints;
        (policy.Min, policy.Max, policy.Factory, policy.Scope, policy.Edition).Should()
            .Be((1, derived, "1000", PolicyScope.System, PolicyDefinition.CloudEdition));

        string Big(int omitted, int pending)
        {
            var body = JsonNode.Parse(PushV2Valid().ElementAt(1)[1].ToString()!)!.AsObject();
            static JsonArray Fps(int from, int n) => new(Enumerable.Range(from, n).Select(i => (JsonNode)i.ToString("x16")).ToArray());
            body["openTruncated"] = omitted;
            body["resolvedPending"] = pending;
            body["absenceProof"] = new JsonObject
            {
                ["status"] = "complete", ["omittedOpenFingerprints"] = Fps(0x1000, omitted), ["pendingResolvedFingerprints"] = Fps(0x100000, pending),
            };
            return body.ToJsonString();
        }
        var half = derived / 2;
        OpsCenterSchemas.PushError(Big(half, derived - half)).Should().BeNull();
        OpsCenterSchemas.PushError(Big(half + 1, derived - half)).Should().Be("/absenceProof");
        OpsCenterSchemas.PushError(Big(derived + 1, 0)).Should().NotBeNull();
    }

    public static IEnumerable<object?[]> PushRaw() =>
        JsonDocument.Parse(File.ReadAllText(SharedPath(Path.Combine("cases", "push.raw.json")))).RootElement.GetProperty("cases").EnumerateArray()
            .Select(c => new object?[] { c.GetProperty("name").GetString()!, c.GetProperty("text").GetString()!, c.GetProperty("path").GetString() })
            .ToList();

    /// <summary>
    /// o3d r3 必修（O3D-I14）：數字照原文判斷，不先轉 double——整數欄位只收整數字面值，0.99999999999999999、1000000000.00000001、1.0、指數、
    /// 超出 double／decimal 範圍的整數都回該欄位路徑，和維運中心一致；任何原文都不拋例外。
    /// </summary>
    [Theory]
    [MemberData(nameof(PushRaw))]
    public void PushRawNumbers_SamePath_NoThrow(string name, string text, string? path) =>
        OpsCenterSchemas.PushError(text).Should().Be(path, name);

    /// <summary>
    /// o3d r3 建議（O3D-I15）：直譯器只支援能和 JavaScript 對齊的形狀，其他在載入時就丟錯（fail closed）：
    /// 陣列形式的 items、數字 const／enum、pattern 超出子集（群組、\d、未跳脫的 .、結尾不是錨點）。現行推送契約都在子集內。
    /// </summary>
    [Fact]
    public void ContractSchema_UnsupportedShapes_FailAtLoad()
    {
        foreach (var file in new[] { "push.v1.schema.json", "push.v2.schema.json" })
            FluentActions.Invoking(() => ContractSchema.Load(File.ReadAllText(SharedPath(file)), file)).Should().NotThrow(file);
        foreach (var bad in new[]
        {
            """{"type":"array","items":[{"type":"integer"}]}""",
            """{"const":1}""",
            """{"enum":["a",2]}""",
            """{"type":"string","pattern":"^(a$)"}""",
            """{"type":"string","pattern":"^\\d$"}""",
            """{"type":"string","pattern":"^.$"}""",
            """{"type":"string","pattern":"^x\\$"}""",
            """{"type":"string","pattern":"a$"}""",
            """{"type":"object","properties":{"a":[]}}""",
            """{"type":"object","required":"a"}""",
        })
            FluentActions.Invoking(() => ContractSchema.Load(bad, "bad")).Should().Throw<InvalidOperationException>(bad);
    }

    /// <summary>#497（O3D-I16）：非整數字面值不比 <c>minimum</c>／<c>maximum</c>，所以 <c>number</c> 型別（含型別陣列）在載入時就拒收。</summary>
    [Theory]
    [InlineData("""{"type":"number","minimum":1}""")]
    [InlineData("""{"type":"object","properties":{"a":{"type":["null","number"]}}}""")]
    public void ContractSchema_NumberType_FailsAtLoad(string bad) =>
        FluentActions.Invoking(() => ContractSchema.Load(bad, "bad")).Should().Throw<InvalidOperationException>();

    /// <summary>#497（O3D-I16）：形狀在子集內但正則本身無效（量詞上下限顛倒、字元範圍顛倒），載入時就拒收，不等到驗證時。</summary>
    [Theory]
    [InlineData("""{"type":"string","pattern":"^a{2,1}$"}""")]
    [InlineData("""{"type":"array","items":{"type":"string","pattern":"^[z-a]$"}}""")]
    public void ContractSchema_InvalidRegex_FailsAtLoad(string bad) =>
        FluentActions.Invoking(() => ContractSchema.Load(bad, "bad")).Should().Throw<InvalidOperationException>();

    /// <summary>o3d r3 建議（O3D-I15）：properties 照 JavaScript 的鍵順序走（陣列索引形式的鍵由小到大排最前），第一個錯誤的路徑和維運中心相同。</summary>
    [Fact]
    public void ContractSchema_PropertiesInJsKeyOrder()
    {
        var schema = ContractSchema.Load("""{"type":"object","properties":{"b":{"const":"x"},"2":{"const":"x"},"1":{"const":"x"}}}""", "order");
        ContractSchema.Error(schema, JsonNode.Parse("""{"b":"y","2":"y","1":"y"}""")).Should().Be("/1");
    }

    /// <summary>o3d §3.1：v2 保留 v1 原有欄位與語意，只多 absenceProof、schema 常數不同（標題參數白名單從 v2 讀，兩版要一致）。</summary>
    [Fact]
    public void PushV2_KeepsV1Fields()
    {
        var v1 = JsonNode.Parse(File.ReadAllText(SharedPath("push.v1.schema.json")))!;
        var v2 = JsonNode.Parse(File.ReadAllText(SharedPath("push.v2.schema.json")))!;
        v2["required"]!.AsArray().Select(r => r!.GetValue<string>()).Should()
            .Equal(v1["required"]!.AsArray().Select(r => r!.GetValue<string>()).Append("absenceProof"));
        foreach (var (key, value) in v1["properties"]!.AsObject().Where(p => p.Key != "schema"))
            JsonNode.DeepEquals(value, v2["properties"]![key]).Should().BeTrue(key);
        v2["properties"]!["schema"]!["const"]!.GetValue<string>().Should().Be("fw.push.v2");
    }

    [Theory]
    [MemberData(nameof(PushValid))]
    public void Push_ValidCases_Pass(string name, string body) =>
        OpsCenterSchemas.PushError(body).Should().BeNull(name);

    [Theory]
    [MemberData(nameof(PushInvalid))]
    public void Push_InvalidCases_Rejected_SamePath(string name, string body, string path)
    {
        // 中心拿這批案例直接驗 v1 schema；產品端 PushError 依 body 的 schema 分派，body 標 v1 時才是同一條路，路徑必須相同
        var error = OpsCenterSchemas.PushError(body);
        if (JsonNode.Parse(body)!["schema"]?.GetValue<string>() == "fw.push.v1") error.Should().Be(path, name);
        else error.Should().NotBeNull(name);
    }

    [Theory]
    [MemberData(nameof(TelemetryValid))]
    public void Telemetry_ValidCases_Pass(string name, string body) =>
        OpsCenterSchemas.TelemetryError(body).Should().BeNull(name);

    [Theory]
    [MemberData(nameof(TelemetryInvalid))]
    public void Telemetry_InvalidCases_Rejected(string name, string body) =>
        OpsCenterSchemas.TelemetryError(body).Should().NotBeNull(name);

    [Theory]
    [MemberData(nameof(ReleasesValid))]
    public void Releases_ValidCases_Pass(string name, string body) =>
        OpsCenterSchemas.ReleasesError(body).Should().BeNull(name);

    [Theory]
    [MemberData(nameof(ReleasesInvalid))]
    public void Releases_InvalidCases_Rejected(string name, string body) =>
        OpsCenterSchemas.ReleasesError(body).Should().NotBeNull(name);

    [Fact]
    public void Cases_NotEmpty()
    {
        TelemetryValid().Should().NotBeEmpty();
        TelemetryInvalid().Should().HaveCountGreaterThanOrEqualTo(5);
        ReleasesValid().Should().NotBeEmpty();
        ReleasesInvalid().Should().NotBeEmpty();
        PushValid().Should().HaveCountGreaterThanOrEqualTo(2);
        PushInvalid().Should().HaveCountGreaterThanOrEqualTo(10);
    }

    [Fact]
    public void Schema_NotJson_RootError() => OpsCenterSchemas.TelemetryError("{").Should().Be("");

    private static readonly TelemetryPayload.Product Product =
        new("0f8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a94", null, "1.2.0", "50309a766abc", "sqlite", "linux", true);

    private static bool AnyRoute(IncidentSource source, string route) => true;

    /// <summary>o3d r2 必修 1：指紋結尾帶換行（.NET 的 <c>$</c> 會放行）是壞指紋，匿名回報不送這件，其他件照送。</summary>
    [Fact]
    public void Build_TrailingNewlineFingerprint_ItemDropped()
    {
        var at = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);
        var built = TelemetryPayload.Build(Product, [Defect(1, IncidentSource.Server, at, "0123456789abcdef\n"), Defect(2, IncidentSource.Server, at)], AnyRoute)!;

        OpsCenterSchemas.TelemetryError(built.Json).Should().BeNull();
        JsonNode.Parse(built.Json)!["items"]!.AsArray().Select(i => i!["fingerprint"]!.GetValue<string>()).Should().Equal("1a2b3c4d5e6f7a8b");
    }

    /// <summary>審查 M1：路由不在已登記的產品樣板就送 null；呼叫框只收產品程式碼格式（伺服器 DynamicModules.*、前端「函式@資產.js」）。</summary>
    [Fact]
    public void Build_UnregisteredRoute_Null_ForeignFrames_Dropped_M1()
    {
        var at = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);
        var client = Defect(1, IncidentSource.Client, at, "0123456789abcdef");
        client.Route = "/dynamic/payroll";
        client.Frames = JsonSerializer.Serialize(new[] { "f@alice@example.org", "f@https://example.invalid/app.js", "onSave@RecordForm.js", "?@RecordForm.js" });
        var server = Defect(2, IncidentSource.Server, at);
        server.Route = "api/v3/dynamic/modules/{key}";
        server.Frames = JsonSerializer.Serialize(new[] { "System.Linq.Enumerable.First", "DynamicModules.App.Foo.Handle", "g@app.js" });
        bool Known(IncidentSource s, string r) => s == IncidentSource.Server ? r == "api/v3/dynamic/modules/{key}" : r == "/dynamic/:moduleKey";

        var built = TelemetryPayload.Build(Product, [client, server], Known)!;

        OpsCenterSchemas.TelemetryError(built.Json).Should().BeNull();
        var items = JsonNode.Parse(built.Json)!["items"]!.AsArray();
        items[0]!["route"].Should().BeNull();
        items[0]!["frames"]!.AsArray().Select(f => f!.GetValue<string>()).Should().Equal("?@RecordForm.js"); // 帶函式名稱的前端框不送（M1 r2）
        items[1]!["route"]!.GetValue<string>().Should().Be("api/v3/dynamic/modules/{key}");
        items[1]!["frames"]!.AsArray().Select(f => f!.GetValue<string>()).Should().Equal("DynamicModules.App.Foo.Handle");
        built.Json.Should().NotContain("payroll").And.NotContain("alice");
    }

    /// <summary>審查 M2：同一個 LastSeenUtc 的事件，水位要帶最後放進去那件的 Id。</summary>
    [Fact]
    public void Build_SameLastSeen_ThroughCarriesId_M2()
    {
        var at = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);
        var built = TelemetryPayload.Build(Product, Enumerable.Range(1, 25).Select(n => Defect(n, IncidentSource.Server, at, n.ToString("x16"))).ToList(), AnyRoute)!;
        built.Count.Should().Be(20);
        built.Through.Should().Be(new TelemetryCursor(at, 20));
    }

    [Theory]
    [InlineData("2026-12-08T09:00:00.0000000Z#42", 42L)]
    [InlineData("2026-12-08T09:00:00.0000000Z", long.MaxValue)]
    public void Cursor_Parse_NewAndOldFormat_M2(string text, long id)
    {
        var c = TelemetryCursor.Parse(text)!;
        c.Should().Be(new TelemetryCursor(new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc), id));
        TelemetryCursor.Parse(c.Format()).Should().Be(c);
        c.Covers(c.Utc, 42).Should().BeTrue();
        c.Covers(c.Utc.AddTicks(1), 1).Should().BeFalse();
        TelemetryCursor.Parse("壞掉#1").Should().BeNull();
        TelemetryCursor.Parse("2026-12-08T09:00:00Z#abc").Should().BeNull();
    }

    private static OpsIncident Defect(long id, IncidentSource source, DateTime lastSeen, string fingerprint = "1a2b3c4d5e6f7a8b") => new()
    {
        Id = id, Fingerprint = fingerprint, FingerprintVersion = 1, Source = source, Category = IncidentCategory.Defect,
        Severity = IncidentSeverity.Warning, Status = IncidentStatus.Open, Code = "X",
        TitleKey = source == IncidentSource.Server ? IncidentTitles.ServerError : IncidentTitles.ClientError,
        TitleParamsJson = IncidentTitles.ToJson(source == IncidentSource.Server
            ? IncidentTitles.Server("InvalidOperationException", "/api/v3/dynamic/modules/{key}", "sales_order")
            : IncidentTitles.Client("TypeError", "/m/{key}", "sales_order")),
        NormalizedMessage = "客戶甲的訂單 {n} 找不到",
        ModuleKey = "sales_order", RuleKind = "rule", RuleId = 7, Route = "api/v3/dynamic/modules/{key}",
        Frames = JsonSerializer.Serialize(new[] { "DynamicModules.App.Foo.Handle", "DynamicModules.App.Bar.Run" }),
        OccurrenceCount = 3, FirstSeenUtc = lastSeen.AddHours(-2).AddMinutes(17), LastSeenUtc = lastSeen,
        FirstVersion = "1.1.0", LastVersion = "1.2.0", LastRequestId = "req-secret-42",
    };

    [Fact]
    public void Build_OnlyWhitelistedFields_HoursTruncated_SchemaValid()
    {
        var at = new DateTime(2026, 12, 8, 9, 41, 27, DateTimeKind.Utc);
        var built = TelemetryPayload.Build(Product, [Defect(1, IncidentSource.Server, at), Defect(2, IncidentSource.Client, at.AddMinutes(5), "0123456789abcdef")], AnyRoute)!;

        built.Count.Should().Be(2);
        built.Through.Should().Be(new TelemetryCursor(at.AddMinutes(5), 2));
        OpsCenterSchemas.TelemetryError(built.Json).Should().BeNull();
        var root = JsonNode.Parse(built.Json)!.AsObject();
        root.Select(p => p.Key).Should().BeEquivalentTo("schema", "installationId", "label", "product", "runtime", "items");
        var item = root["items"]![0]!.AsObject();
        item.Select(p => p.Key).Should().BeEquivalentTo("fingerprint", "fingerprintVersion", "source", "exceptionType", "titleKey", "route",
            "frames", "count", "firstSeenHour", "lastSeenHour", "firstVersion", "lastVersion");
        item["firstSeenHour"]!.GetValue<string>().Should().Be("2026-12-08T07:00:00Z");
        item["lastSeenHour"]!.GetValue<string>().Should().Be("2026-12-08T09:00:00Z");
        item["exceptionType"]!.GetValue<string>().Should().Be("InvalidOperationException");
        root["items"]![1]!["exceptionType"]!.GetValue<string>().Should().Be("TypeError");
        // 訊息原文、模組代碼、規則、請求識別都不送
        built.Json.Should().NotContain("客戶甲").And.NotContain("sales_order").And.NotContain("req-secret-42").And.NotContain("normalizedMessage")
            .And.NotContain("moduleKey");
    }

    [Theory]
    [InlineData(IncidentSource.Server, IncidentCategory.Config)]
    [InlineData(IncidentSource.Server, IncidentCategory.Infra)]
    [InlineData(IncidentSource.Health, IncidentCategory.Defect)]
    public void Build_NotProductDefect_Skipped(IncidentSource source, IncidentCategory category)
    {
        var i = Defect(1, source, new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc));
        i.Category = category;
        TelemetryPayload.Build(Product, [i], AnyRoute).Should().BeNull();
    }

    [Fact]
    public void Build_BadFieldValues_ReplacedWithSafeValues()
    {
        var i = Defect(1, IncidentSource.Server, new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc));
        i.TitleParamsJson = IncidentTitles.ToJson(IncidentTitles.Server("bad type with spaces", null, null));
        i.Route = "/api/客戶/1";
        i.Frames = JsonSerializer.Serialize(new[] { "含中文的框", "DynamicModules.Ok.Run", "a b" });
        i.FirstVersion = "版本一";
        var built = TelemetryPayload.Build(Product with { Commit = "not-hex!" }, [i], AnyRoute)!;
        OpsCenterSchemas.TelemetryError(built.Json).Should().BeNull();
        var item = JsonNode.Parse(built.Json)!["items"]![0]!;
        item["exceptionType"]!.GetValue<string>().Should().Be("Error");
        item["route"].Should().BeNull();
        item["frames"]!.AsArray().Select(f => f!.GetValue<string>()).Should().Equal("DynamicModules.Ok.Run");
        item["firstVersion"]!.GetValue<string>().Should().Be("unknown");
        JsonNode.Parse(built.Json)!["product"]!["commit"]!.GetValue<string>().Should().Be("unknown");
    }

    [Fact]
    public void Build_Over16KB_DropsNewestFirst()
    {
        var at = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);
        var longFrames = JsonSerializer.Serialize(Enumerable.Range(0, 3).Select(n => "DynamicModules." + new string('A', 180) + n).ToArray());
        var incidents = Enumerable.Range(0, 20).Select(n =>
        {
            var i = Defect(n + 1, IncidentSource.Server, at.AddMinutes(n), n.ToString("x16"));
            i.Frames = longFrames;
            i.Route = "/" + new string('r', 190);
            return i;
        }).ToList();
        var built = TelemetryPayload.Build(Product, incidents, AnyRoute)!;
        built.Count.Should().BeLessThan(20);
        System.Text.Encoding.UTF8.GetByteCount(built.Json).Should().BeLessThanOrEqualTo(TelemetryPayload.MaxBytes);
        built.Through.Should().Be(new TelemetryCursor(at.AddMinutes(built.Count - 1), built.Count), "從最舊的開始放，水位停在最後放進去的那件");
    }

    private static IEnumerable<object[]> Cases(string file, string? section, string kind) =>
        CaseElements(file, section, kind).Select(c => new object[] { c.GetProperty("name").GetString()!, c.GetProperty("body").GetRawText() });

    private static IEnumerable<JsonElement> CaseElements(string file, string? section, string kind)
    {
        var root = JsonDocument.Parse(File.ReadAllText(SharedPath(Path.Combine("cases", file)))).RootElement.Clone();
        var node = section is null ? root : root.GetProperty(section);
        return node.GetProperty(kind).EnumerateArray().ToList();
    }

    private static string SharedPath(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "shared", "ops-center", relative))) dir = dir.Parent;
        if (dir is null) throw new FileNotFoundException($"找不到 shared/ops-center/{relative}");
        return Path.Combine(dir.FullName, "shared", "ops-center", relative);
    }
}
