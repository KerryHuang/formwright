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
    private static readonly PushSnapshot.Instance Inst = new("1.2.0", "abc1234", "postgres");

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

        var built = PushSnapshot.Build(T0, Inst, "ok", [("db.connect", "ok")], incidents, []);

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
            Incident(1, titleParams: """{"exceptionType":"InvalidOperationException","secret":"王小明","route":"/api/{key}","value":"7","failures":3}"""),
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
}
