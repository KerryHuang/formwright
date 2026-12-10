using System.Text;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.OpsService.Center;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Ops;

/// <summary>
/// 事件快照的組裝（O3 設計 §5.2）：依嚴重度、最近發生取前 200 件、其餘算進 openTruncated；標題參數只留契約列的鍵；
/// 格式不合的事件不送也算進截斷（維運中心才不會判成消失）；雜湊不含 generatedUtc 與 resolved；組出來的快照合契約。
/// </summary>
public class PushSnapshotTests
{
    private static readonly DateTime T0 = new(2026, 12, 8, 1, 0, 0, DateTimeKind.Utc);
    private static readonly PushSnapshot.Instance Inst = new("1.2.0", "abc1234", "postgres", 1);

    private static OpsIncident Incident(long id, IncidentSeverity severity = IncidentSeverity.Warning, string? fingerprint = null,
        string titleParams = """{"exceptionType":"InvalidOperationException"}""", int minutes = 0) => new()
    {
        Id = id, Fingerprint = fingerprint ?? id.ToString("x16"), FingerprintVersion = 1, Source = IncidentSource.Server,
        Category = IncidentCategory.Defect, Severity = severity, Status = IncidentStatus.Open, Code = "System.Collections.Generic.List`1",
        TitleKey = "ops.title.serverError", TitleParamsJson = titleParams, NormalizedMessage = "客戶 王小明 無法出貨",
        OccurrenceCount = 2, FirstSeenUtc = T0, LastSeenUtc = T0.AddMinutes(minutes), FirstVersion = "1.2.0", LastVersion = "1.2.0",
        LastRequestId = "bad id with spaces",
    };

    [Fact]
    public void Over200_TakesBySeverityThenRecent_RestTruncated()
    {
        var incidents = Enumerable.Range(1, 201).Select(i => Incident(i, minutes: i)).ToList();
        incidents.Add(Incident(500, IncidentSeverity.Critical, minutes: 0));

        // 只看件數上限：位元組上限放寬（位元組截斷另見 LongestFields_*）
        var built = PushSnapshot.Build(T0, Inst, "ok", [("db.connect", "ok")], incidents, [], maxBytes: 10_000_000);

        OpsCenterSchemas.PushError(built.Json).Should().BeNull();
        var body = JsonNode.Parse(built.Json)!;
        var open = body["open"]!.AsArray();
        open.Should().HaveCount(200);
        body["openTruncated"]!.GetValue<int>().Should().Be(2);
        open[0]!["id"]!.GetValue<long>().Should().Be(500, "嚴重的排最前面");
        open[1]!["id"]!.GetValue<long>().Should().Be(201, "同嚴重度取最近發生的");
        open[0]!["code"]!.GetValue<string>().Should().Be("System.Collections.Generic.List_1", "代碼的非法字元換掉");
        open[0]!.AsObject().ContainsKey("lastRequestId").Should().BeTrue();
        open[0]!["lastRequestId"].Should().BeNull("不合格式的請求編號不送");
        built.Json.Should().NotContain("王小明");
    }

    [Fact]
    public void TitleParams_OnlyContractKeys_BadValuesDropped_BadFingerprintTruncated()
    {
        var built = PushSnapshot.Build(T0, Inst, "warning", [("disk.free", "warning"), ("bad code!", "ok"), ("x", "weird")], [
            Incident(1, titleParams: """{"exceptionType":"InvalidOperationException","secret":"王小明","route":"/api/{key}","value":"7","failures":3,"serverCode":1000}"""),
            Incident(2, fingerprint: "NOT-HEX"),
        ], []);

        OpsCenterSchemas.PushError(built.Json).Should().BeNull();
        var body = JsonNode.Parse(built.Json)!;
        body["open"]!.AsArray().Should().ContainSingle();
        body["openTruncated"]!.GetValue<int>().Should().Be(1, "格式不合的不送、算進截斷");
        body["open"]![0]!["titleParams"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("exceptionType", "route", "failures");
        body["health"]!["checks"]!.AsArray().Select(c => c!["code"]!.GetValue<string>()).Should().Equal("disk.free");
    }

    [Fact]
    public void Hash_IgnoresGeneratedAndResolved_ThroughIsLastResolved()
    {
        var open = new List<OpsIncident> { Incident(1) };
        var resolved = Incident(2);
        resolved.Status = IncidentStatus.Resolved;
        resolved.ResolvedUtc = T0.AddMinutes(3);
        resolved.ResolvedReason = IncidentResolvedReason.Recovered;

        var a = PushSnapshot.Build(T0, Inst, "ok", [], open, []);
        var b = PushSnapshot.Build(T0.AddMinutes(5), Inst, "ok", [], open, [resolved]);

        b.Hash.Should().Be(a.Hash);
        a.Through.Should().BeNull();
        b.Through.Should().Be(new TelemetryCursor(T0.AddMinutes(3), 2));
        OpsCenterSchemas.PushError(b.Json).Should().BeNull();
        JsonNode.Parse(b.Json)!["resolved"]![0]!["reason"]!.GetValue<string>().Should().Be("recovered");
        PushSnapshot.Build(T0, Inst, "ok", [], [Incident(1, IncidentSeverity.Critical)], []).Hash.Should().NotBe(a.Hash);
    }

    /// <summary>
    /// 審查 M1：200 件、每個欄位都填到最長（含 JSON 會跳脫成 6 位元組的字元），加 200 件結案與 100 項檢查；
    /// 整份不超過共用的位元組上限、合契約；未結從排序尾端丟、算進 openTruncated；結案也按位元組截，水位只到實際放進去的最後一件。
    /// </summary>
    [Fact]
    public void LongestFields_200_FitsUnderByteLimit_ValidContract_M1()
    {
        var incidents = Enumerable.Range(1, 200).Select(i => Longest(i, minutes: i)).ToList();
        var resolved = Enumerable.Range(1, 200).Select(i => ResolvedAt(1000 + i, minutes: i)).ToList();
        var checks = Enumerable.Range(0, 100).Select(i => (i.ToString("d3") + new string('c', 97), "notApplicable")).ToList();
        var inst = new PushSnapshot.Instance("1" + new string('9', 49), new string('f', 64), "postgres", 1440);

        var built = PushSnapshot.Build(T0, inst, "critical", checks, incidents, resolved);

        Encoding.UTF8.GetByteCount(built.Json).Should().BeLessThanOrEqualTo(OpsCenterSchemas.PushMaxBytes);
        OpsCenterSchemas.PushError(built.Json).Should().BeNull();
        var body = JsonNode.Parse(built.Json)!;
        var open = body["open"]!.AsArray();
        open.Count.Should().BeInRange(1, 199);
        body["openTruncated"]!.GetValue<int>().Should().Be(200 - open.Count);
        (built.OpenCount + built.Truncated).Should().Be(200);
        open.Select(o => o!["id"]!.GetValue<long>()).Should().Equal(Enumerable.Range(0, open.Count).Select(i => 200L - i), "從排序尾端丟（最近的先放）");
        var res = body["resolved"]!.AsArray();
        res.Count.Should().BeGreaterThan(0, "結案保留預算，事件多時也送得出");
        res.Select(r => r!["fingerprint"]!.GetValue<string>()).Should().Equal(resolved.Take(res.Count).Select(r => r.Fingerprint), "只取前段");
        built.Through.Should().Be(new TelemetryCursor(T0.AddMinutes(res.Count), 1000 + res.Count), "水位只推進到放進去的最後一件");
    }

    /// <summary>上限很小時：結案最多先佔四分之一預算，剩下給未結；放不下的結案不送、水位不越過它。</summary>
    [Fact]
    public void SmallLimit_ResolvedKeepsQuarter_ThroughStopsAtLastSent_M1()
    {
        var incidents = Enumerable.Range(1, 50).Select(i => Incident(i, minutes: i)).ToList();
        var resolved = Enumerable.Range(1, 50).Select(i => ResolvedAt(1000 + i, minutes: i)).ToList();

        // 水位之後共 60 件已結案（另 10 件還在緩衝內，沒進結案清單）
        var built = PushSnapshot.Build(T0, Inst, "ok", [], incidents, resolved, maxBytes: 8_000, resolvedBacklog: 60);

        Encoding.UTF8.GetByteCount(built.Json).Should().BeLessThanOrEqualTo(8_000);
        OpsCenterSchemas.PushError(built.Json).Should().BeNull();
        var body = JsonNode.Parse(built.Json)!;
        var res = body["resolved"]!.AsArray();
        res.Count.Should().BeInRange(1, 49);
        body["open"]!.AsArray().Count.Should().BeInRange(1, 49);
        built.Through.Should().Be(new TelemetryCursor(T0.AddMinutes(res.Count), 1000 + res.Count));
        body["resolvedPending"]!.GetValue<int>().Should().Be(60 - res.Count, "複審 r2 M1：沒放進來的結案（下一頁與緩衝內）都算待送");

        var none = PushSnapshot.Build(T0, Inst, "ok", [], [], resolved, maxBytes: 1_100, resolvedBacklog: 50);
        JsonNode.Parse(none.Json)!["resolved"]!.AsArray().Should().BeEmpty("一件都放不下");
        JsonNode.Parse(none.Json)!["resolvedPending"]!.GetValue<int>().Should().Be(50);
        JsonNode.Parse(PushSnapshot.Build(T0, Inst, "ok", [], [], []).Json)!["resolvedPending"]!.GetValue<int>().Should().Be(0);
        none.Through.Should().BeNull("水位不動，下一輪再送");
    }

    /// <summary>
    /// 複審 r4 M1：未結、結案清單、待送數從同一個查詢結果切出。複審的交錯時序（讀完結案清單、數待送之前 A 回歸重開）在單一查詢下
    /// 不會發生：A 在這份結果裡要嘛是已結案（進清單）、要嘛是未結（進 open），B（緩衝內）一定算進待送，維運中心不會把 B 判成消失。
    /// </summary>
    [Fact]
    public void Split_OneResult_PendingFromSameRows_M1r4()
    {
        var generated = T0.AddMinutes(10);
        var settled = generated.AddSeconds(-60);
        var open = Incident(1);
        var a = ResolvedAt(2, minutes: 5); // 已過緩衝
        var b = ResolvedAt(3, minutes: 9); // 結案才 30 秒（T0+9:30 前），還在緩衝內
        b.ResolvedUtc = generated.AddSeconds(-30);

        var rows = PushSnapshot.Split([open, a, b], settled, firstPush: false);
        rows.Unresolved.Select(i => i.Id).Should().Equal(1);
        rows.Resolved.Select(i => i.Id).Should().Equal(2);
        rows.Backlog.Should().Be(2);
        var body = JsonNode.Parse(PushSnapshot.Build(generated, Inst, "ok", [], rows.Unresolved, rows.Resolved, resolvedBacklog: rows.Backlog).Json)!;
        body["resolved"]!.AsArray().Should().HaveCount(1);
        body["resolvedPending"]!.GetValue<int>().Should().Be(1, "B 在緩衝內，算待送");

        // 同一份結果裡 A 已經回歸重開：A 進 open、不在結案清單，B 仍算待送
        var reopened = Incident(2);
        rows = PushSnapshot.Split([open, reopened, b], settled, firstPush: false);
        rows.Unresolved.Select(i => i.Id).Should().Equal(1, 2);
        rows.Resolved.Should().BeEmpty();
        body = JsonNode.Parse(PushSnapshot.Build(generated, Inst, "ok", [], rows.Unresolved, rows.Resolved, resolvedBacklog: rows.Backlog).Json)!;
        body["open"]!.AsArray().Select(o => o!["id"]!.GetValue<long>()).Should().BeEquivalentTo([1L, 2L]);
        body["resolvedPending"]!.GetValue<int>().Should().Be(1);

        // 第一次推送不送結案，水位之後已結案的都算待送；結案清單最多 200 件、依結案時間由舊到新
        PushSnapshot.Split([open, a, b], settled, firstPush: true).Resolved.Should().BeEmpty();
        var many = Enumerable.Range(1, 205).Select(i => ResolvedAt(100 + i, minutes: -i)).ToList();
        var split = PushSnapshot.Split(many, settled, firstPush: false);
        split.Resolved.Should().HaveCount(PushSnapshot.MaxResolved);
        split.Resolved[0].Id.Should().Be(305, "最舊的先送");
        split.Backlog.Should().Be(205);
    }

    /// <summary>複審 r4 M2：雜湊算「有沒有待送」：由有轉無時一定變（維運中心才會補做延後的消失判定）；件數變但仍有待送時不變。</summary>
    [Fact]
    public void Hash_ChangesWhenPendingClears_NotOnCount_M2r4()
    {
        var open = new[] { Incident(1) };
        string Hash(int backlog) => PushSnapshot.Build(T0, Inst, "ok", [], open, [], resolvedBacklog: backlog).Hash;
        Hash(3).Should().Be(Hash(1));
        Hash(1).Should().NotBe(Hash(0));
    }

    private static OpsIncident ResolvedAt(long id, int minutes)
    {
        var r = Incident(id);
        r.Status = IncidentStatus.Resolved;
        r.ResolvedUtc = T0.AddMinutes(minutes);
        r.ResolvedReason = IncidentResolvedReason.RuleDeleted;
        return r;
    }

    /// <summary>每個欄位都填到契約允許的最長；字串參數用 JSON 會跳脫成 \u003C 的字元（最壞情況）。</summary>
    private static OpsIncident Longest(long id, int minutes)
    {
        var p = new JsonObject();
        foreach (var (key, max) in SchemaTitleParams()) p[key] = max is { } m ? JsonValue.Create(m) : new string('<', 200);
        return new OpsIncident
        {
            Id = id, Fingerprint = id.ToString("x16"), FingerprintVersion = 1000, Source = IncidentSource.Client,
            Category = IncidentCategory.Defect, Severity = IncidentSeverity.Warning, Status = IncidentStatus.Acknowledged,
            Code = new string('+', 100), TitleKey = "ops.title." + new string('a', 90), TitleParamsJson = p.ToJsonString(),
            ModuleKey = new string('m', 100), RuleKind = new string('k', 20), RuleId = 9_007_199_254_740_991, Route = "/" + new string('r', 199),
            OccurrenceCount = 1_000_000_000_000, FirstSeenUtc = T0, LastSeenUtc = T0.AddMinutes(minutes),
            FirstVersion = "1" + new string('9', 49), LastVersion = "1" + new string('8', 49), LastRequestId = new string('q', 100),
            Regression = true, ReopenCount = 1_000_000_000,
        };
    }

    /// <summary>契約列的標題參數（讀 shared 的 schema，不在測試另列一份）：鍵 → 整數的上限（字串是 null）。</summary>
    private static IEnumerable<(string Key, long? Maximum)> SchemaTitleParams()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "shared", "ops-center", "push.v1.schema.json"))) dir = dir.Parent;
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "shared", "ops-center", "push.v1.schema.json")))!;
        return schema["properties"]!["open"]!["items"]!["properties"]!["titleParams"]!["properties"]!.AsObject()
            .Select(p => (p.Key, p.Value!["type"]!.GetValue<string>() == "integer" ? p.Value!["maximum"]!.GetValue<long>() : (long?)null)).ToList();
    }
}
