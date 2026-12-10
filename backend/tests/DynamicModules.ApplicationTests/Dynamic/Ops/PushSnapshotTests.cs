using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.OpsService.Center;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Ops;

/// <summary>
/// 事件快照的組裝（O3 設計 §5.2）：依嚴重度、最近發生取前 200 件、其餘算進 openTruncated；標題參數只留契約列的鍵；
/// 雜湊不含 generatedUtc 與 resolved；組出來的快照合契約。o3d（設計 2026-12-10）：v2 缺席證明、計數只涵蓋合格指紋、成員進雜湊。
/// </summary>
public class PushSnapshotTests
{
    private static readonly DateTime T0 = new(2026, 12, 8, 1, 0, 0, DateTimeKind.Utc);
    private static readonly PushSnapshot.Instance Inst = new("1.2.0", "abc1234", "postgres", 1);
    /// <summary>政策「缺席證明指紋上限」的出廠值（讀登記本身，不抄數字）。</summary>
    private static readonly int ProofMax = int.Parse(PolicyCatalog.OpsCenterPushProofMaxFingerprints.Factory, CultureInfo.InvariantCulture);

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
        var built = PushSnapshot.Build(T0, Inst, "ok", [("db.connect", "ok")], incidents, [], ProofMax, maxBytes: 10_000_000);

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
    public void TitleParams_OnlyContractKeys_BadValuesDropped_BadFingerprintExcluded()
    {
        var built = PushSnapshot.Build(T0, Inst, "warning", [("disk.free", "warning"), ("bad code!", "ok"), ("x", "weird")], [
            Incident(1, titleParams: """{"exceptionType":"InvalidOperationException","secret":"王小明","route":"/api/{key}","value":"7","failures":3,"serverCode":1000}"""),
            Incident(2, fingerprint: "NOT-HEX"),
        ], [], ProofMax);

        OpsCenterSchemas.PushError(built.Json).Should().BeNull();
        var body = JsonNode.Parse(built.Json)!;
        body["open"]!.AsArray().Should().ContainSingle();
        body["openTruncated"]!.GetValue<int>().Should().Be(0, "O3D-T10：格式不合的指紋不在同步集合，不送、不算截斷、不進證明");
        body["absenceProof"]!["status"]!.GetValue<string>().Should().Be("complete");
        built.Json.Should().NotContain("NOT-HEX");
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

        var a = PushSnapshot.Build(T0, Inst, "ok", [], open, [], ProofMax);
        var b = PushSnapshot.Build(T0.AddMinutes(5), Inst, "ok", [], open, [resolved], ProofMax);

        b.Hash.Should().Be(a.Hash);
        a.Through.Should().BeNull();
        b.Through.Should().Be(new TelemetryCursor(T0.AddMinutes(3), 2));
        OpsCenterSchemas.PushError(b.Json).Should().BeNull();
        JsonNode.Parse(b.Json)!["resolved"]![0]!["reason"]!.GetValue<string>().Should().Be("recovered");
        PushSnapshot.Build(T0, Inst, "ok", [], [Incident(1, IncidentSeverity.Critical)], [], ProofMax).Hash.Should().NotBe(a.Hash);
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

        var built = PushSnapshot.Build(T0, inst, "critical", checks, incidents, resolved, ProofMax);

        Encoding.UTF8.GetByteCount(built.Json).Should().BeLessThanOrEqualTo(OpsCenterSchemas.PushMaxBytes);
        OpsCenterSchemas.PushError(built.Json).Should().BeNull();
        var body = JsonNode.Parse(built.Json)!;
        built.ProofStatus.Should().Be("complete", "O3D-U2：從未結尾端減明細就放得下證明");
        body["absenceProof"]!["omittedOpenFingerprints"]!.AsArray().Should().HaveCount(200 - body["open"]!.AsArray().Count);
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
        var backlog = resolved.Concat(Enumerable.Range(1, 10).Select(i => ResolvedAt(2000 + i, minutes: 100 + i))).ToList();
        var built = PushSnapshot.Build(T0, Inst, "ok", [], incidents, resolved, ProofMax, maxBytes: 8_000, backlog: backlog);

        Encoding.UTF8.GetByteCount(built.Json).Should().BeLessThanOrEqualTo(8_000);
        OpsCenterSchemas.PushError(built.Json).Should().BeNull();
        var body = JsonNode.Parse(built.Json)!;
        var res = body["resolved"]!.AsArray();
        res.Count.Should().BeInRange(1, 49);
        body["open"]!.AsArray().Count.Should().BeInRange(1, 49);
        built.Through.Should().Be(new TelemetryCursor(T0.AddMinutes(res.Count), 1000 + res.Count));
        body["resolvedPending"]!.GetValue<int>().Should().Be(60 - res.Count, "複審 r2 M1：沒放進來的結案（下一頁與緩衝內）都算待送");

        var none = PushSnapshot.Build(T0, Inst, "ok", [], [], resolved, ProofMax, maxBytes: 1_100);
        JsonNode.Parse(none.Json)!["resolved"]!.AsArray().Should().BeEmpty("一件都放不下");
        JsonNode.Parse(none.Json)!["resolvedPending"]!.GetValue<int>().Should().Be(50);
        none.ProofStatus.Should().Be("byteBudgetExceeded", "50 個指紋也放不下：送空證明、退回全域守衛");
        JsonNode.Parse(PushSnapshot.Build(T0, Inst, "ok", [], [], [], ProofMax).Json)!["resolvedPending"]!.GetValue<int>().Should().Be(0);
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
        rows.Backlog.Select(i => i.Id).Should().Equal(2, 3);
        var body = JsonNode.Parse(PushSnapshot.Build(generated, Inst, "ok", [], rows.Unresolved, rows.Resolved, ProofMax, backlog: rows.Backlog).Json)!;
        body["resolved"]!.AsArray().Should().HaveCount(1);
        body["resolvedPending"]!.GetValue<int>().Should().Be(1, "B 在緩衝內，算待送");
        body["absenceProof"]!["pendingResolvedFingerprints"]!.AsArray().Select(f => f!.GetValue<string>()).Should().Equal(b.Fingerprint);

        // 同一份結果裡 A 已經回歸重開：A 進 open、不在結案清單，B 仍算待送
        var reopened = Incident(2);
        rows = PushSnapshot.Split([open, reopened, b], settled, firstPush: false);
        rows.Unresolved.Select(i => i.Id).Should().Equal(1, 2);
        rows.Resolved.Should().BeEmpty();
        body = JsonNode.Parse(PushSnapshot.Build(generated, Inst, "ok", [], rows.Unresolved, rows.Resolved, ProofMax, backlog: rows.Backlog).Json)!;
        body["open"]!.AsArray().Select(o => o!["id"]!.GetValue<long>()).Should().BeEquivalentTo([1L, 2L]);
        body["resolvedPending"]!.GetValue<int>().Should().Be(1);
        body["absenceProof"]!["pendingResolvedFingerprints"]!.AsArray().Select(f => f!.GetValue<string>()).Should().Equal(b.Fingerprint);

        // 第一次推送不送結案，水位之後已結案的都算待送；結案清單最多 200 件、依結案時間由舊到新
        PushSnapshot.Split([open, a, b], settled, firstPush: true).Resolved.Should().BeEmpty();
        var many = Enumerable.Range(1, 205).Select(i => ResolvedAt(100 + i, minutes: -i)).ToList();
        var split = PushSnapshot.Split(many, settled, firstPush: false);
        split.Resolved.Should().HaveCount(PushSnapshot.MaxResolved);
        split.Resolved[0].Id.Should().Be(305, "最舊的先送");
        split.Backlog.Should().HaveCount(205);
    }

    /// <summary>
    /// O3D-AC3（取代 v1 的複審 r4 M2 取捨）：v2 雜湊含完整排序後的兩份證明；待送 [D, B] 換成 [B, C]、件數與其他都不變，雜湊仍不同；
    /// 只換來源列順序、成員不變則相同；省略未結同一案例；待送由有轉無照樣會變。
    /// </summary>
    [Fact]
    public void Hash_ProofMembersChange_SameCount_HashDiffers_AC3()
    {
        var open = new[] { Incident(1) };
        OpsIncident Buffered(long id) => ResolvedAt(id, minutes: 30);
        string Hash(IReadOnlyList<OpsIncident> backlog, IReadOnlyList<OpsIncident>? unresolved = null) =>
            PushSnapshot.Build(T0, Inst, "ok", [], unresolved ?? open, [], ProofMax, backlog: backlog).Hash;
        var (d, b, c) = (Buffered(0xd1), Buffered(0xb1), Buffered(0xc1));
        Hash([d, b]).Should().NotBe(Hash([b, c]), "成員變、件數不變");
        Hash([d, b]).Should().Be(Hash([b, d]), "只換來源列順序");
        Hash([d]).Should().NotBe(Hash([]), "待送由有轉無");

        OpsIncident Hidden(long id) { var i = Incident(id); i.TitleKey = "not a title"; return i; }
        Hash([], [Incident(1), Hidden(0xa1), Hidden(0xd2)]).Should().NotBe(Hash([], [Incident(1), Hidden(0xa1), Hidden(0xe9)]), "省略未結成員變");
        Hash([], [Incident(1), Hidden(0xa1), Hidden(0xd2)]).Should().Be(Hash([], [Hidden(0xd2), Incident(1), Hidden(0xa1)]));
    }

    /// <summary>
    /// O3D-AC1、AC7（§9 第 2 項本段必修）：待送證明是水位之後「全部」合格指紋的結案扣掉實際送出的，涵蓋緩衝內、分頁之外與被位元組擠掉的；
    /// resolvedPending＝|B|−|R|，原始前段裡的壞指紋（null 列）不算有效送出、不在 B，游標可以越過它，但不越過沒送的合格結案。
    /// </summary>
    [Fact]
    public void PendingProof_AllBacklogMinusSent_NullRowNotCounted_AC1_AC7()
    {
        var bad = ResolvedAt(10, minutes: 1);
        bad.Fingerprint = "NOT-HEX";
        var r1 = ResolvedAt(11, minutes: 2);
        var buffered = ResolvedAt(12, minutes: 9);
        var badBuffered = ResolvedAt(13, minutes: 9);
        badBuffered.Fingerprint = "ALSO-BAD";

        var built = PushSnapshot.Build(T0, Inst, "ok", [], [Incident(1)], [bad, r1], ProofMax, backlog: [bad, r1, buffered, badBuffered]);

        OpsCenterSchemas.PushError(built.Json).Should().BeNull();
        var body = JsonNode.Parse(built.Json)!;
        body["resolved"]!.AsArray().Select(r => r!["fingerprint"]!.GetValue<string>()).Should().Equal(r1.Fingerprint);
        body["resolvedPending"]!.GetValue<int>().Should().Be(1, "|B|=2（r1、緩衝內）−|R|=1；不是 4 − 前段 2");
        Pending(body).Should().Equal(buffered.Fingerprint);
        built.Through.Should().Be(new TelemetryCursor(T0.AddMinutes(2), 11), "越過前段的壞指紋，停在最後送出的合格結案");
        built.Json.Should().NotContain("NOT-HEX").And.NotContain("ALSO-BAD");

        // 分頁之外與被位元組擠掉的合格結案都在待送證明，游標不越過它們
        var page = Enumerable.Range(1, 40).Select(i => ResolvedAt(100 + i, minutes: i)).ToList();
        var small = PushSnapshot.Build(T0, Inst, "ok", [], [], page.Take(30).ToList(), ProofMax, maxBytes: 3_500, backlog: page);
        OpsCenterSchemas.PushError(small.Json).Should().BeNull();
        var sb = JsonNode.Parse(small.Json)!;
        var sent = sb["resolved"]!.AsArray().Count;
        sent.Should().BeInRange(1, 29);
        small.ProofStatus.Should().Be("complete");
        Pending(sb).Should().Equal(page.Skip(sent).Select(r => r.Fingerprint));
        sb["resolvedPending"]!.GetValue<int>().Should().Be(40 - sent);
        small.Through.Should().Be(new TelemetryCursor(T0.AddMinutes(sent), 100 + sent));
    }

    /// <summary>
    /// O3D-AC2、AC7：省略未結證明是合格指紋的未結扣掉實際送出的明細，涵蓋件數截斷（200 件之外）、位元組截斷，以及標題不合格式而沒送明細、
    /// 但指紋合格的事件（仍受保護）；openTruncated＝|U|−|O|；壞指紋的未結排除在外，不擋住完整證明。
    /// </summary>
    [Fact]
    public void OmittedProof_CountByteAndBadTitle_Covered_BadFingerprintExcluded_AC2_AC7()
    {
        var incidents = Enumerable.Range(1, 203).Select(i => Incident(i, minutes: i)).ToList();
        var badTitle = Incident(900, IncidentSeverity.Critical);
        badTitle.TitleKey = "not a title";
        incidents.Add(badTitle);
        incidents.Add(Incident(901, fingerprint: "NOT-HEX"));

        var built = PushSnapshot.Build(T0, Inst, "ok", [], incidents, [], ProofMax, maxBytes: 10_000_000);
        OpsCenterSchemas.PushError(built.Json).Should().BeNull();
        var body = JsonNode.Parse(built.Json)!;
        var sentIds = body["open"]!.AsArray().Select(o => o!["id"]!.GetValue<long>()).ToHashSet();
        sentIds.Should().HaveCount(200);
        var expected = incidents.Where(i => i.Fingerprint != "NOT-HEX" && !sentIds.Contains(i.Id)).Select(i => i.Fingerprint)
            .Order(StringComparer.Ordinal).ToList();
        expected.Should().Contain(badTitle.Fingerprint).And.HaveCount(4);
        Omitted(body).Should().Equal(expected);
        body["openTruncated"]!.GetValue<int>().Should().Be(4);
        built.ProofStatus.Should().Be("complete");

        // 位元組截斷：最長欄位的事件放不完，被擠掉的都在省略清單
        var longest = Enumerable.Range(1, 120).Select(i => Longest(i, minutes: i)).ToList();
        var byBytes = PushSnapshot.Build(T0, Inst, "ok", [], longest, [], ProofMax);
        OpsCenterSchemas.PushError(byBytes.Json).Should().BeNull();
        var bb = JsonNode.Parse(byBytes.Json)!;
        var kept = bb["open"]!.AsArray().Select(o => o!["fingerprint"]!.GetValue<string>()).ToHashSet();
        kept.Count.Should().BeInRange(1, 119);
        Omitted(bb).Should().Equal(longest.Select(i => i.Fingerprint).Where(f => !kept.Contains(f)).Order(StringComparer.Ordinal));
        byBytes.ProofStatus.Should().Be("complete");
    }

    /// <summary>
    /// O3D-T10、AC7（r2 必修 1）：指紋結尾帶換行（"…a1\n"）也是壞指紋。.NET 正則的 <c>$</c> 會匹配結尾換行之前，若照收，
    /// 它會進同步集合與證明、本機驗證放行，維運中心（JavaScript）卻拒收整份，卡住每一輪。必須排除在 U、B 與證明之外、不送明細，整輪照常 complete。
    /// </summary>
    [Fact]
    public void TrailingNewlineFingerprint_ExcludedFromSets_NotBlocking_T10()
    {
        var lfOpen = Incident(1, IncidentSeverity.Critical, fingerprint: "00000000000000a1\n");
        lfOpen.TitleKey = "not a title";
        var lfResolved = ResolvedAt(2, minutes: 1);
        lfResolved.Fingerprint = "00000000000000b1\n";
        var ok = ResolvedAt(3, minutes: 2);

        var built = PushSnapshot.Build(T0, Inst, "ok", [], [lfOpen, Incident(4)], [lfResolved, ok], ProofMax, backlog: [lfResolved, ok]);

        OpsCenterSchemas.PushError(built.Json).Should().BeNull();
        built.ProofStatus.Should().Be("complete");
        var body = JsonNode.Parse(built.Json)!;
        Omitted(body).Should().BeEmpty();
        body["openTruncated"]!.GetValue<int>().Should().Be(0);
        Pending(body).Should().BeEmpty();
        body["resolvedPending"]!.GetValue<int>().Should().Be(0);
        body["resolved"]!.AsArray().Select(r => r!["fingerprint"]!.GetValue<string>()).Should().Equal(ok.Fingerprint);
        built.Json.Should().NotContain("a1\\n").And.NotContain("b1\\n");
        built.Through.Should().Be(new TelemetryCursor(T0.AddMinutes(2), 3));
    }

    /// <summary>O3D-AC5：兩份清單合計 N 可完整送出；N−1（兩份各自都沒超、合計超）兩個陣列清空、狀態 fingerprintLimitExceeded，件數照實際、結案頁與水位不變、雜湊不同。</summary>
    [Fact]
    public void ProofLimit_TotalN_Complete_Over_FingerprintLimitExceeded_AC5()
    {
        OpsIncident Hidden(long id) { var i = Incident(id); i.TitleKey = "not a title"; return i; }
        var unresolved = new[] { Incident(1), Hidden(0xa1), Hidden(0xa2), Hidden(0xa3) };
        var page = new[] { ResolvedAt(0xe1, minutes: 1) };
        var backlog = page.Concat([ResolvedAt(0xb1, minutes: 30), ResolvedAt(0xb2, minutes: 30)]).ToList();

        var fits = PushSnapshot.Build(T0, Inst, "ok", [], unresolved, page, 5, backlog: backlog);
        var over = PushSnapshot.Build(T0, Inst, "ok", [], unresolved, page, 4, backlog: backlog);

        fits.ProofStatus.Should().Be("complete");
        Omitted(JsonNode.Parse(fits.Json)!).Should().HaveCount(3);
        Pending(JsonNode.Parse(fits.Json)!).Should().HaveCount(2);
        over.ProofStatus.Should().Be("fingerprintLimitExceeded");
        var ob = JsonNode.Parse(over.Json)!;
        OpsCenterSchemas.PushError(over.Json).Should().BeNull();
        Omitted(ob).Should().BeEmpty();
        Pending(ob).Should().BeEmpty();
        ob["openTruncated"]!.GetValue<int>().Should().Be(3);
        ob["resolvedPending"]!.GetValue<int>().Should().Be(2);
        ob["resolved"]!.ToJsonString().Should().Be(JsonNode.Parse(fits.Json)!["resolved"]!.ToJsonString(), "正式結案照送");
        over.Through.Should().Be(fits.Through);
        over.Hash.Should().NotBe(fits.Hash);
    }

    /// <summary>
    /// O3D-AC6（O3D-U2）：總件數沒超限、但精確 UTF-8 放不下時從未結排序尾端減明細（移入省略清單、件數重算），至少留最高優先一件，結案頁不變；
    /// 完整證明剛好放得下與差一個位元組各測一次；刪到底線仍放不下回 byteBudgetExceeded 並還原基準明細；移除使指紋超政策值回 fingerprintLimitExceeded。
    /// </summary>
    [Fact]
    public void ByteBudget_DropsOpenTail_KeepsTop_ResolvedUntouched_AC6()
    {
        OpsIncident Hidden(long id) { var i = Incident(id); i.TitleKey = "not a title"; return i; }
        var top = Incident(1, IncidentSeverity.Critical);
        var second = Incident(2);
        var unresolved = new[] { top, second }.Concat(Enumerable.Range(0x100, 300).Select(i => Hidden(i))).ToList();
        var page = new[] { ResolvedAt(0xe1, minutes: 1) };
        PushSnapshot.Built At(int bytes, int? proofMax = null) =>
            PushSnapshot.Build(T0, Inst, "ok", [], unresolved, page, proofMax ?? ProofMax, maxBytes: bytes);

        var free = At(1_000_000);
        free.ProofStatus.Should().Be("complete");
        var size = Encoding.UTF8.GetByteCount(free.Json);
        At(size).Json.Should().Be(free.Json, "剛好放得下：不減明細");

        var minus = At(size - 1);
        OpsCenterSchemas.PushError(minus.Json).Should().BeNull();
        Encoding.UTF8.GetByteCount(minus.Json).Should().BeLessThanOrEqualTo(size - 1);
        minus.ProofStatus.Should().Be("complete");
        var mb = JsonNode.Parse(minus.Json)!;
        mb["open"]!.AsArray().Select(o => o!["id"]!.GetValue<long>()).Should().Equal(1L);
        Omitted(mb).Should().Contain(second.Fingerprint).And.HaveCount(301);
        mb["openTruncated"]!.GetValue<int>().Should().Be(301);
        mb["resolved"]!.ToJsonString().Should().Be(JsonNode.Parse(free.Json)!["resolved"]!.ToJsonString(), "不為證明縮減結案頁");
        minus.Through.Should().Be(free.Through);

        var floor = At(Encoding.UTF8.GetByteCount(minus.Json) - 1);
        floor.ProofStatus.Should().Be("byteBudgetExceeded");
        var fb = JsonNode.Parse(floor.Json)!;
        OpsCenterSchemas.PushError(floor.Json).Should().BeNull();
        fb["open"]!.AsArray().Should().HaveCount(2, "還原基準明細，不丟正常明細");
        Omitted(fb).Should().BeEmpty();
        fb["openTruncated"]!.GetValue<int>().Should().Be(300);
        floor.Through.Should().Be(free.Through, "水位不因嘗試組證明而遺失");

        var limited = At(size - 1, proofMax: 300);
        limited.ProofStatus.Should().Be("fingerprintLimitExceeded", "減一件明細就變 301 個指紋，超過政策值");
        JsonNode.Parse(limited.Json)!["open"]!.AsArray().Should().HaveCount(2);
    }

    /// <summary>O3D-AC7：合格指紋的結案組不出明細（沒有結案時間）時本機驗證失敗，不送、水位不動；不能用非完整證明掩蓋。</summary>
    [Fact]
    public void ValidResolvedWithoutItem_LocalError_AC7()
    {
        var broken = ResolvedAt(11, minutes: 2);
        broken.ResolvedUtc = null;
        var built = PushSnapshot.Build(T0, Inst, "ok", [], [Incident(1)], [broken], ProofMax, backlog: [broken]);
        built.Error.Should().NotBeNull();
    }

    /// <summary>O3D-AC12：空系統送完整空證明（狀態 complete、兩個空陣列、兩個計數 0）。</summary>
    [Fact]
    public void Empty_CompleteEmptyProof_AC12()
    {
        var built = PushSnapshot.Build(T0, Inst, "unknown", [], [], [], ProofMax);
        OpsCenterSchemas.PushError(built.Json).Should().BeNull();
        var body = JsonNode.Parse(built.Json)!;
        body["schema"]!.GetValue<string>().Should().Be("fw.push.v2");
        body["absenceProof"]!.ToJsonString().Should().Be("""{"status":"complete","omittedOpenFingerprints":[],"pendingResolvedFingerprints":[]}""");
    }

    private static List<string> Omitted(JsonNode body) =>
        body["absenceProof"]!["omittedOpenFingerprints"]!.AsArray().Select(f => f!.GetValue<string>()).ToList();

    private static List<string> Pending(JsonNode body) =>
        body["absenceProof"]!["pendingResolvedFingerprints"]!.AsArray().Select(f => f!.GetValue<string>()).ToList();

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
