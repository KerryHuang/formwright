using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Application.Dynamic.OpsService.Monitor;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Ops;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.OpsService.Center;

/// <summary>
/// 排程工作 <c>ops.centerpush</c>（O3 設計 §5.1、§5.5、§12.2）：雲端版每一輪把目前的事件快照整份推給廠商維運中心。
/// 地端版照註冊（排程器表要有一列，換版別不必補列），一輪直接結束、不呼叫 client（地端一律不推，寫死）。
/// </summary>
public sealed class OpsCenterPushJob : IScheduledJob
{
    public const string JobKey = "ops.centerpush";

    public string Key => JobKey;

    public PolicyDefinition Interval => PolicyCatalog.OpsCenterPushMinutes;

    public async Task<JobOutcome> RunAsync(JobRunContext context, CancellationToken ct)
    {
        // 排程器沒有「略過」狀態：地端回成功、不做事（同 ops.telemetry 在雲端版的作法）
        if (context.Services.GetRequiredService<IOpsEnvironment>().Edition != PolicyDefinition.CloudEdition)
            return new JobOutcome(ScheduledJobStatus.Succeeded);
        await context.Services.GetRequiredService<OpsCenterPush>().RunRoundAsync(context.Fence, ct);
        return new JobOutcome(ScheduledJobStatus.Succeeded);
    }
}

/// <summary>
/// 推送流程（§5.5）：組快照 → 本機驗契約 → 快照有變（或結案清單不同）時先寫原文到「最近送出內容」→ 簽章送出 → 寫回結果。
/// 每一步的寫入各自一個交易，HTTP 不在交易內。快照沒變的成功心跳不記送出紀錄；失敗只在結果代碼改變時記一列（不每分鐘一列）。
/// 連續失敗不在產品內開事件或寄信（§5.5 最後一點）；只有格式被拒（400／413）或本機組出不合格的快照才開產品缺陷事件。
/// </summary>
public sealed class OpsCenterPush(
    IOpsCenterClient client, IOpsEnvironment env, IDatabaseInfo database, ISystemSettingRepository settings, IOpsIncidentRepository incidents,
    OpsMonitorReader monitor, ISender sender, IIncidentInbox inbox, CachedSystemPolicy policy, TimeProvider time, ILogger<OpsCenterPush> logger)
{
    public async Task RunRoundAsync(Func<JobLeaseFence?> fence, CancellationToken ct)
    {
        if (env.Edition != PolicyDefinition.CloudEdition || !client.PushConfigured) return;

        var generated = time.GetUtcNow().UtcDateTime;
        // 先讀本輪的政策值，再一次查出事件（o3d §4.1 第 1 步）：推送間隔隨快照送給維運中心（§6.3，o3c r2 審查 S2）；
        // 缺席證明指紋上限決定這一輪能不能送完整證明（O3D-U1），只影響後續快照
        var interval = await policy.IntAsync(PolicyCatalog.OpsCenterPushMinutes, ct);
        var proofMax = await policy.IntAsync(PolicyCatalog.OpsCenterPushProofMaxFingerprints, ct);
        var watermark = TelemetryCursor.Parse(await settings.GetValueAsync(OpsCenterKeys.PushedThrough, ct));
        // 結案清單只取「結案時間早於組快照時間減緩衝」的：結案時間在交易裡就定了，較早結案的交易可能較晚提交，
        // 水位若先越過它就永遠漏送（審查 S4）；緩衝之內的留到下一輪
        var settled = generated.AddSeconds(-ResolvedSettleSeconds);
        // 第一次推送沒有水位：之前結案的事件維運中心本來就不知道，不送；水位從緩衝起點開始
        var from = watermark ?? new TelemetryCursor(settled, long.MaxValue);
        // 未結、結案清單、待送結案一次讀出（複審 r4 M1）：分開讀時，中間有事件結案或回歸重開，可能兩邊都沒有它、待送數也少算，被判成消失。
        // 缺席證明也只由這份結果切出（o3d §4.1），不另查 COUNT 或存在性清單補證明
        var rows = PushSnapshot.Split(await incidents.ListForPushAsync(from.Utc, from.Id, ct), settled, firstPush: watermark is null);
        var unresolved = rows.Unresolved;
        var resolved = rows.Resolved;
        var states = await monitor.StatesAsync(unresolved, ct);
        var built = PushSnapshot.Build(generated, new PushSnapshot.Instance(env.Version, env.Commit, database.Provider, interval),
            OpsMonitorReader.Overall(states.Select(s => s.Status)), states.Select(s => (s.Code, s.Status)).ToList(), unresolved, resolved,
            proofMax, backlog: rows.Backlog);
        var through = resolved.Count > 0 ? built.Through : watermark is null ? new TelemetryCursor(settled, long.MaxValue) : null;

        // 本機驗證（o3d §4.1 第 6 步）：組裝不變式、契約（含證明的跨欄位限制）與精確 UTF-8 大小，都過才送
        var localError = built.Error ?? OpsCenterSchemas.PushError(built.Json)
            ?? (Encoding.UTF8.GetByteCount(built.Json) > OpsCenterSchemas.PushMaxBytes ? "" : null);
        if (localError is not null)
        {
            // 組不出合格的快照（不該發生）：不送、水位不動、開產品缺陷事件，下一輪再組（事件內容變了就可能恢復）
            logger.LogError("事件快照組裝結果不合契約，沒有送出，欄位 {Path}", localError);
            Rejected(null, localError);
            Lease(await sender.Send(new SaveCenterSettingsRequest(fence(), Failure("invalidPayload", null, null)), ct));
            return;
        }

        var previous = await settings.GetValueAsync(OpsCenterKeys.LastPushResult, ct);
        var previousFailed = previous is not null && !SuccessCodes.Contains(previous);
        var digest = Sha256(built.Hash + "|" + string.Join(",", resolved.Select(r => $"{r.Fingerprint}@{r.ResolvedUtc:O}")));
        var changed = digest != await settings.GetValueAsync(OpsCenterKeys.PushLoggedDigest, ct);
        // 先寫原文再送（§5.5）只在上一輪成功時做：上一輪已經失敗，這一輪多半照樣失敗，先寫 sending 就會每輪一列（審查 S5）；
        // 這時改成送完再看——結果代碼和上一輪一樣就不記，不一樣才補記一列。恢復成功一定記，內容沒變也記（複審 r2 S1：
        // 否則「最近送出內容」停在失敗那列，看不出已經恢復）
        long? logId = changed && !previousFailed ? await BeginAsync(fence, built, ct) : null;

        var reply = await client.PostPushAsync(built.Json, ct);
        var (code, success, skew) = Interpret(reply);
        var values = success ? Success(code, through) : Failure(code, reply.Status, skew);
        if (logId is null && (success ? previousFailed : code != previous))
            logId = await BeginAsync(fence, built, ct);
        if (logId is not null) values[OpsCenterKeys.PushLoggedDigest] = digest;

        var summary = OpsCenterTelemetry.Summary(reply) is { } s ? skew is { } k ? $"{s} skew={k}" : s : null;
        Lease(logId is { } id
            ? await sender.Send(new FinishCenterSendRequest(fence(), id, reply.Status, code, summary, reply.DurationMs, values, null), ct)
            : await sender.Send(new SaveCenterSettingsRequest(fence(), values), ct));
    }

    private async Task<long> BeginAsync(Func<JobLeaseFence?> fence, PushSnapshot.Built built, CancellationToken ct) =>
        (long)Lease(await sender.Send(new BeginCenterSendRequest(fence(), OpsCenterSentLog.KindPush, PushPath, built.Json, built.OpenCount), ct)).Data!;

    public const string PushPath = "/v1/push";

    /// <summary>算成功的結果代碼（同 §13.1 的「正常」）。</summary>
    private static readonly HashSet<string> SuccessCodes = new(StringComparer.Ordinal) { "accepted", "unchanged", "staleSnapshot" };

    /// <summary>
    /// 結案清單的緩衝秒數（技術限制，§17）：結案時間早於「組快照時間 − 這個秒數」的才送。比寫入鎖的出廠等待上限（30 秒）長，
    /// 一般的結案交易在這段時間內已經提交或放棄；比它更久才提交的仍可能漏送（已知限制，設計 §20）。
    /// </summary>
    public const int ResolvedSettleSeconds = 60;

    /// <summary>回應處理（§5.5 回應表）：回 (結果代碼, 算不算成功, 時鐘差秒數)。</summary>
    private (string Code, bool Success, long? Skew) Interpret(OpsCenterReply reply)
    {
        var bodyCode = OpsCenterTelemetry.BodyField(reply.Body, "code");
        switch (reply.Status)
        {
            case 200:
                return (bodyCode == "unchanged" ? "unchanged" : "accepted", true, null);
            case 409 when bodyCode == "staleSnapshot":
                // 時鐘倒退或重送：當成功處理（較新的快照已經送到）
                return ("staleSnapshot", true, null);
            case 401 when bodyCode == "clockSkew":
                long? skew = reply.SentTimestamp is { } sent && reply.ServerTime is { } server ? sent - server : null;
                logger.LogWarning("事件推送被維運中心拒收：本機時鐘與維運中心差 {Seconds} 秒", skew);
                return ("clockSkew", false, skew);
            case 401:
                var keyCode = bodyCode is "unknownKey" or "keyRevoked" or "badSignature" ? bodyCode : "badSignature";
                logger.LogError("事件推送被維運中心拒收（{Code}）：推送金鑰無效或已撤銷，請聯絡廠商換金鑰", keyCode);
                return (keyCode, false, null);
            case 400 or 413:
                var path = OpsCenterTelemetry.BodyField(reply.Body, "path");
                logger.LogError("事件推送格式被維運中心拒收（{Status}），欄位 {Path}", reply.Status, path);
                Rejected(reply.Status, path);
                return ("invalidPayload", false, null);
            default:
                return (OpsCenterTelemetry.ResultCodeOf(reply), false, null);
        }
    }

    private Dictionary<string, string?> Success(string code, TelemetryCursor? through)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [OpsCenterKeys.LastPushUtc] = OpsCenterTelemetry.Iso(time.GetUtcNow().UtcDateTime),
            [OpsCenterKeys.LastPushResult] = code,
        };
        if (through is not null) values[OpsCenterKeys.PushedThrough] = through.Format();
        return values;
    }

    private Dictionary<string, string?> Failure(string code, int? status, long? skew) => new(StringComparer.Ordinal)
    {
        [OpsCenterKeys.LastPushResult] = code,
        [OpsCenterKeys.LastPushFailure] = new PushFailure(code, time.GetUtcNow().UtcDateTime, status, skew).ToJson(),
    };

    /// <summary>產品缺陷事件 <c>ops.title.centerPushRejected</c>（§12.8）：參數只有 HTTP 狀態與契約的欄位路徑（不含值）。</summary>
    private void Rejected(int? status, string? path)
    {
        var p = new Dictionary<string, object>(StringComparer.Ordinal);
        if (status is { } s) p["status"] = (long)s;
        if (path is not null && Regex.IsMatch(path, "^(/[A-Za-z0-9_]{1,50}){0,6}$")) p["path"] = path;
        inbox.Post(new IncidentSignal
        {
            Fingerprint = ErrorFingerprint.ForInfra("server", IncidentTitles.CenterPushRejected), Source = IncidentSource.Server,
            Category = IncidentCategory.Defect, Severity = IncidentSeverity.Warning, Code = "centerPushRejected",
            TitleKey = IncidentTitles.CenterPushRejected, TitleParams = p, OccurredUtc = time.GetUtcNow().UtcDateTime, Version = env.Version,
        });
    }

    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static ServiceResult Lease(ServiceResult r) =>
        r.IsSuccess ? r
        : r.Code == JobLeaseFence.LostCode ? throw new JobLeaseLostException(OpsCenterPushJob.JobKey)
        : throw new InvalidOperationException($"維運中心寫入失敗：{r.Code}");
}

/// <summary>最近一次推送失敗（<c>opsCenter.lastPushFailure</c>）。<see cref="SkewSeconds"/>：本機比維運中心快幾秒（負數是慢）。</summary>
public sealed record PushFailure(string Code, DateTime AtUtc, int? HttpStatus, long? SkewSeconds)
{
    public static PushFailure? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<PushFailure>(json, Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Web);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}

/// <summary>
/// 事件快照 <c>fw.push.v2</c> 的組裝（O3 設計 §5.2，白名單寫死；o3d 設計 2026-12-10 §3、§4）：只放契約列的欄位，任何欄位不合格式就換成安全值或丟掉；
/// 不送正規化訊息、樣本、呼叫框、通知、稽核。<c>titleParams</c> 只留契約列的鍵（單一來源是 schema，<see cref="OpsCenterSchemas.PushTitleParams"/>）。
/// 未結事件依嚴重度、最近發生取前 200 件，其餘（含標題組不出合格內容的）算進 <c>openTruncated</c>，指紋列進缺席證明，維運中心就不會把它們判成消失。
/// 同步集合與兩個計數只涵蓋合格指紋（O3D-T10）：格式不合的指紋不可能等於維運中心任何一件，不送、不正規化、不計數。
/// </summary>
public static partial class PushSnapshot
{
    /// <summary>快照的件數上限（技術限制，§5.2、§17）。</summary>
    public const int MaxOpen = 200, MaxResolved = 200, MaxChecks = 100;

    /// <summary>
    /// 按位元組截斷時留的餘裕（技術限制，§17）：預算是 <see cref="OpsCenterSchemas.PushMaxBytes"/> 減這個值，
    /// 吸收 <c>openTruncated</c> 位數等估算差；組完仍超過上限時逐件再丟，保證送出的 body 不超過上限。
    /// 單一來源是共用 <c>limits.json</c> 的 <c>pushByteMargin</c>（證明指紋的技術上界也由它推導，o3d §5.1）。
    /// </summary>
    public static readonly int ByteMargin = OpsCenterSchemas.PushByteMargin;

    public const string Schema = "fw.push.v2";

    /// <summary>缺席證明的狀態（o3d §3.1，公開通訊機制）：完整、指紋超過政策或技術上限、位元組放不下。</summary>
    public const string ProofComplete = "complete", ProofFingerprintLimit = "fingerprintLimitExceeded", ProofByteBudget = "byteBudgetExceeded";

    /// <summary>
    /// 一輪要用的事件：未結（依 Id）、這一輪的結案清單（已過緩衝、依水位順序最多 <see cref="MaxResolved"/> 件）、
    /// 水位之後的全部已結案（依水位順序、含緩衝內與分頁之外；o3d §4.1 第 1 步保留完整列，待送證明由它算）。
    /// </summary>
    public sealed record Rows(IReadOnlyList<OpsIncident> Unresolved, IReadOnlyList<OpsIncident> Resolved, IReadOnlyList<OpsIncident> Backlog);

    /// <summary>
    /// 把同一個查詢的結果（<see cref="IOpsIncidentRepository.ListForPushAsync"/>）切成三份（複審 r4 M1）：待送由同一份結果算，
    /// 不再是「另一次 COUNT − 清單長度」，不會因為兩次讀取之間有事件重開而少算。第一次推送不送結案（水位從緩衝起點開始），
    /// 但初始水位之後（含緩衝內）的結案仍在 <see cref="Rows.Backlog"/>，列進待送證明。
    /// </summary>
    public static Rows Split(IReadOnlyList<OpsIncident> rows, DateTime settledUtc, bool firstPush)
    {
        var unresolved = rows.Where(i => i.Status != IncidentStatus.Resolved).OrderBy(i => i.Id).ToList();
        var backlog = rows.Where(i => i.Status == IncidentStatus.Resolved && i.ResolvedUtc is not null)
            .OrderBy(i => i.ResolvedUtc).ThenBy(i => i.Id).ToList();
        List<OpsIncident> resolved = firstPush ? [] : backlog.TakeWhile(i => i.ResolvedUtc < settledUtc).Take(MaxResolved).ToList();
        return new Rows(unresolved, resolved, backlog);
    }

    /// <summary>實例資訊；<see cref="PushIntervalMinutes"/> 是政策「事件推送間隔」目前的值（契約範圍 1–1440，超出就夾到範圍內）。</summary>
    public sealed record Instance(string Version, string Commit, string Database, int PushIntervalMinutes);

    /// <summary>
    /// 組好的快照：原文、雜湊、放進去的未結件數、沒放進去的合格未結件數、結案清單放到哪裡（成功後水位推進到這裡）、缺席證明狀態；
    /// <see cref="Error"/> 不是 null 時組裝不變式不成立（例如合格指紋的結案組不出明細），不能送（o3d §3.2 最後一點）。
    /// </summary>
    public sealed record Built(string Json, string Hash, int OpenCount, int Truncated, TelemetryCursor? Through, string ProofStatus, string? Error = null);

    private static readonly HashSet<string> CheckStatuses = new(StringComparer.Ordinal)
        { "ok", "warning", "critical", "error", "notConfigured", "notApplicable", "pending" };

    private sealed record ResolvedItem(
        [property: JsonPropertyName("fingerprint")] string Fingerprint,
        [property: JsonPropertyName("resolvedUtc")] string ResolvedUtc,
        [property: JsonPropertyName("reason")] string Reason);

    /// <summary>缺席證明（o3d §3.1）：兩個陣列各自 ordinal 排序；非完整狀態兩個都是空的。</summary>
    private sealed record Proof(
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("omittedOpenFingerprints")] IReadOnlyList<string> Omitted,
        [property: JsonPropertyName("pendingResolvedFingerprints")] IReadOnlyList<string> Pending);

    /// <summary>
    /// 組快照（§5.2；o3d §4.1）。件數之外再按 UTF-8 位元組截斷（M1 r2）：未結事件依嚴重度、最近發生排序後從尾端丟，丟掉的算進 <c>openTruncated</c>；
    /// 結案清單先保留最多四分之一的預算（事件多時也送得出結案，不會一直被未結事件擠掉），只取前段，水位只推進到實際放進去的最後一件。
    /// <paramref name="backlog"/> 是水位之後的全部已結案（含緩衝內與分頁之外；null 表示就是 <paramref name="resolved"/>），
    /// 扣掉實際送出的有效結案就是待送證明與 <c>resolvedPending</c>。
    /// 缺席證明（O3D-U2）：先照原規則組出預留非完整空殼的基準快照，再由實際送出的明細算兩份證明；放不下時從未結排序尾端逐件移入省略清單
    /// （至少留最高優先一件），不縮結案頁。合計超過 <paramref name="proofMaxFingerprints"/>（政策值）或技術上界、或刪到底線仍放不下，
    /// 還原基準快照、送對應的非完整狀態。
    /// </summary>
    public static Built Build(DateTime generatedUtc, Instance instance, string overall, IReadOnlyList<(string Code, string Status)> checks,
        IReadOnlyList<OpsIncident> unresolved, IReadOnlyList<OpsIncident> resolved, int proofMaxFingerprints, int? maxBytes = null,
        IReadOnlyList<OpsIncident>? backlog = null)
    {
        var limit = maxBytes ?? OpsCenterSchemas.PushMaxBytes;
        var proofCap = Math.Min(proofMaxFingerprints, OpsCenterSchemas.PushProofMaxFingerprints);
        // 同步集合只涵蓋合格指紋（O3D-T10）：U＝未結、B＝水位之後的全部已結案
        var syncedOpen = unresolved.Where(i => FingerprintPattern().IsMatch(i.Fingerprint)).Select(i => i.Fingerprint).ToList();
        var syncedResolved = (backlog ?? resolved).Where(i => FingerprintPattern().IsMatch(i.Fingerprint)).Select(i => i.Fingerprint).ToList();
        var candidates = unresolved
            .OrderByDescending(i => i.Severity).ThenByDescending(i => i.LastSeenUtc).ThenByDescending(i => i.Id)
            .Select(Item).OfType<Dictionary<string, object?>>().Take(MaxOpen).ToList();
        var health = new
        {
            overall = overall is "ok" or "warning" or "critical" ? overall : "unknown",
            checks = checks.Where(c => CheckCodePattern().IsMatch(c.Code) && CheckStatuses.Contains(c.Status))
                .Take(MaxChecks).Select(c => new { code = c.Code, status = c.Status }).ToList(),
        };
        // 結案清單只能取前段（水位是順序游標）：格式不合的不送，但仍算「處理過」，水位可以越過它（它不在 B，也不扣 pending）
        var resolvedSource = resolved.Take(MaxResolved).ToList();
        var resolvedItems = resolvedSource.Select(r => FingerprintPattern().IsMatch(r.Fingerprint) && r.ResolvedUtc is not null
            ? new ResolvedItem(r.Fingerprint, Iso(r.ResolvedUtc.Value), Camel(r.ResolvedReason ?? IncidentResolvedReason.Manual))
            : null).ToList();
        var inst = new
        {
            version = VersionOr(instance.Version),
            commit = CommitPattern().IsMatch(instance.Commit) ? instance.Commit : "unknown",
            database = instance.Database is "postgres" ? "postgres" : "sqlite",
            pushIntervalMinutes = Math.Clamp(instance.PushIntervalMinutes, 1, 1440),
        };
        var emptyProof = new Proof(ProofFingerprintLimit, [], []); // 最長的狀態字串：預算按它算，換成其他非完整狀態一定放得下

        // resolvedCount 是處理過的水位前段長度（含壞指紋的 null 列），不是送出數；送出數只算有效明細（§9 第 2 項）
        string Compose(List<Dictionary<string, object?>> open, int resolvedCount, Proof proof, out string hash)
        {
            var sent = resolvedItems.Take(resolvedCount).OfType<ResolvedItem>().ToList();
            var truncated = syncedOpen.Count - open.Count;
            var pending = syncedResolved.Count - sent.Count;
            // v2 雜湊（o3d §4.2、O3D-T6）：版本標記、open、health、openTruncated、「有沒有待送的結案」，加上證明狀態與完整排序後的兩份指紋陣列。
            // generatedUtc 與 resolved 仍不算（每次都可能不同，維運中心拿雜湊判斷「沒變」，§5.4）。
            // v1 只算「有沒有待送」、件數不算，理由是避免每結案一件都算有變；v2 為了 O3D-AC3 改算成員：待送成員換了（件數不變）而雜湊不變的話，
            // 已離開待送清單的事件會被心跳捷徑跳過、永遠不判消失。代價是成員進出的輪次多一次完整比對與送出紀錄（設計 §4.2 估算）
            hash = Sha256(JsonSerializer.Serialize(new
            {
                schema = Schema, open = open.Select(HashView), health, openTruncated = truncated, resolvedPending = pending > 0, absenceProof = proof,
            }));
            return JsonSerializer.Serialize(new
            {
                schema = Schema,
                generatedUtc = Iso(generatedUtc),
                instance = inst,
                health,
                open,
                openTruncated = truncated,
                resolved = sent,
                // 還沒送的合格結案數（|B| − |R|）：v1 中心看到大於 0 時不判定消失；v2 完整證明時改看清單
                resolvedPending = pending,
                absenceProof = proof,
                snapshotHash = hash,
            });
        }

        // 預算：上限 − 餘裕 − 空殼（open、resolved 都空、openTruncated 與 resolvedPending 取最大位數、最長的非完整證明空殼）；每件多一個逗號
        var budget = limit - ByteMargin - Bytes(Compose([], 0, emptyProof, out _));
        static int Size(object item) => JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
        var resolvedSizes = resolvedItems.Select(r => r is null ? 0 : Size(r)).ToList();
        var openSizes = candidates.Select(Size).ToList();

        var resolvedCount = Prefix(resolvedSizes, Math.Min(budget / 4, resolvedSizes.Sum()));
        var openCount = Prefix(openSizes, budget - resolvedSizes.Take(resolvedCount).Sum());
        resolvedCount = Prefix(resolvedSizes, budget - openSizes.Take(openCount).Sum());
        var open = candidates.Take(openCount).ToList();
        var json = Compose(open, resolvedCount, emptyProof, out var hash);
        // 估算之外的保險：仍超過就先丟結案、再丟未結，直到不超過上限
        while (Bytes(json) > limit && (resolvedCount > 0 || open.Count > 0))
        {
            if (resolvedCount > 0) resolvedCount--;
            else open.RemoveAt(open.Count - 1);
            json = Compose(open, resolvedCount, emptyProof, out hash);
        }

        var sentResolved = resolvedItems.Take(resolvedCount).OfType<ResolvedItem>().Select(r => r.Fingerprint).ToHashSet(StringComparer.Ordinal);
        var last = resolvedSource.Take(resolvedCount).LastOrDefault(r => r.ResolvedUtc is not null);
        var through = last is null ? null : new TelemetryCursor(DateTime.SpecifyKind(last.ResolvedUtc!.Value, DateTimeKind.Utc), last.Id);
        // 處理過的前段裡，合格指紋的結案一定要真的送出：組不出明細就本機失敗，不能讓水位越過它（§4.1 第 6 步）
        if (resolvedSource.Take(resolvedCount).Any(r => FingerprintPattern().IsMatch(r.Fingerprint) && !sentResolved.Contains(r.Fingerprint)))
            return new Built(json, hash, open.Count, syncedOpen.Count - open.Count, through, ProofFingerprintLimit, "/resolved");

        var pendingProof = syncedResolved.Where(f => !sentResolved.Contains(f)).Order(StringComparer.Ordinal).ToList();
        List<string> OmittedOf(List<Dictionary<string, object?>> o)
        {
            var shown = o.Select(i => (string)i["fingerprint"]!).ToHashSet(StringComparer.Ordinal);
            return syncedOpen.Where(f => !shown.Contains(f)).Order(StringComparer.Ordinal).ToList();
        }

        // 證明按最終明細算（O3D-T4）；放不下就從未結尾端逐件移入省略清單，每次重算件數、位元組與雜湊（O3D-U2）
        var floor = open.Count > 0 ? 1 : 0;
        var trial = new List<Dictionary<string, object?>>(open);
        var status = ProofByteBudget;
        while (true)
        {
            var omitted = OmittedOf(trial);
            if (omitted.Count + pendingProof.Count > proofCap)
            {
                status = ProofFingerprintLimit;
                break;
            }
            var withProof = Compose(trial, resolvedCount, new Proof(ProofComplete, omitted, pendingProof), out var proofHash);
            if (Bytes(withProof) <= limit)
                return new Built(withProof, proofHash, trial.Count, syncedOpen.Count - trial.Count, through, ProofComplete);
            if (trial.Count <= floor) break;
            trial.RemoveAt(trial.Count - 1);
        }
        // 退回全域守衛：還原基準明細（正常明細與水位不因嘗試組證明而丟失），兩個陣列空
        json = Compose(open, resolvedCount, new Proof(status, [], []), out hash);
        return new Built(json, hash, open.Count, syncedOpen.Count - open.Count, through, status);
    }

    /// <summary>
    /// 算雜湊用的一件：推送機制自己開的「推送被拒」事件（<c>ops.title.centerPushRejected</c>）每輪被拒就多一次，
    /// 它的次數、最近發生、版本、請求編號不算「快照有變」，否則持續被拒時每輪都記一列送出紀錄（比照 O3-T46，審查 S5）。
    /// </summary>
    private static Dictionary<string, object?> HashView(Dictionary<string, object?> item)
    {
        if (!Equals(item["titleKey"], IncidentTitles.CenterPushRejected)) return item;
        var view = new Dictionary<string, object?>(item);
        foreach (var key in new[] { "count", "lastSeenUtc", "lastVersion", "lastRequestId" }) view.Remove(key);
        return view;
    }

    /// <summary>從頭依序放，放到第一件放不下為止（不跳著放：未結事件的排序就是優先順序，結案清單是水位順序）。</summary>
    private static int Prefix(IReadOnlyList<int> sizes, int budget)
    {
        var used = 0;
        for (var i = 0; i < sizes.Count; i++)
        {
            if (used + sizes[i] > budget) return i;
            used += sizes[i];
        }
        return sizes.Count;
    }

    private static int Bytes(string json) => Encoding.UTF8.GetByteCount(json);

    /// <summary>一件未結事件；指紋或標題代碼不合格式回 null（不送）。指紋合格而標題不合的算進 openTruncated、列進省略證明；指紋不合的不在同步集合。</summary>
    private static Dictionary<string, object?>? Item(OpsIncident i)
    {
        if (!FingerprintPattern().IsMatch(i.Fingerprint) || !TitleKeyPattern().IsMatch(i.TitleKey)) return null;
        return new Dictionary<string, object?>
        {
            ["id"] = Math.Max(1, i.Id),
            ["fingerprint"] = i.Fingerprint,
            ["fingerprintVersion"] = Math.Clamp(i.FingerprintVersion, 1, 1000),
            ["source"] = Camel(i.Source),
            ["category"] = Camel(i.Category),
            ["severity"] = Camel(i.Severity),
            ["status"] = i.Status == IncidentStatus.Acknowledged ? "acknowledged" : "open",
            ["code"] = CodeOf(i.Code),
            ["titleKey"] = i.TitleKey,
            ["titleParams"] = Params(i.TitleParamsJson),
            ["moduleKey"] = i.ModuleKey is { } m && ModuleKeyPattern().IsMatch(m) ? m : null,
            ["ruleKind"] = i.RuleKind is { } k && RuleKindPattern().IsMatch(k) ? k : null,
            ["ruleId"] = i.RuleId is >= 0 ? i.RuleId : null,
            ["route"] = i.Route is { } r && RoutePattern().IsMatch(r) ? r : null,
            ["count"] = Math.Clamp((long)i.OccurrenceCount, 1, 1_000_000_000_000),
            ["firstSeenUtc"] = Iso(i.FirstSeenUtc),
            ["lastSeenUtc"] = Iso(i.LastSeenUtc),
            ["firstVersion"] = VersionOr(i.FirstVersion),
            ["lastVersion"] = VersionOr(i.LastVersion),
            ["lastRequestId"] = i.LastRequestId is { } q && RequestIdPattern().IsMatch(q) ? q : null,
            ["regression"] = i.Regression,
            ["reopenCount"] = Math.Clamp(i.ReopenCount, 0, 1_000_000_000),
        };
    }

    /// <summary>標題參數只留契約列的鍵、型別要對、字串要合格式；其餘丟掉（白名單，§5.2）。存的 JSON 讀不回來就送空物件。</summary>
    private static SortedDictionary<string, object> Params(string? json)
    {
        var result = new SortedDictionary<string, object>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, object>? p;
        try
        {
            p = IncidentTitles.FromJson(json);
        }
        catch (JsonException)
        {
            return result;
        }
        if (p is null) return result;
        foreach (var (key, value) in p)
        {
            if (!OpsCenterSchemas.PushTitleParams.TryGetValue(key, out var rule)) continue;
            if (rule.IsInteger ? value is long n && n >= rule.Minimum && n <= rule.Maximum : value is string s && ParamPattern().IsMatch(s))
                result[key] = value;
        }
        return result;
    }

    private static string CodeOf(string code)
    {
        var cleaned = CodeCharPattern().Replace(code, "_");
        if (cleaned.Length > 100) cleaned = cleaned[..100];
        return cleaned.Length == 0 ? "unknown" : cleaned;
    }

    private static string Camel<T>(T value) where T : struct, Enum => OpsMonitorReader.Camel(value);

    internal static string Iso(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH':'mm':'ss'.'fff'Z'", CultureInfo.InvariantCulture);

    private static string VersionOr(string? v) => v is not null && VersionPattern().IsMatch(v) ? v : "unknown";

    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    [GeneratedRegex(@"^[0-9a-f]{16}\z")] // \z：.NET 的 $ 會放行結尾換行，維運中心（JavaScript）不收（o3d r2）
    private static partial Regex FingerprintPattern();

    [GeneratedRegex(@"^ops\.title\.[A-Za-z0-9_.]{1,90}\z")]
    private static partial Regex TitleKeyPattern();

    [GeneratedRegex(@"[^A-Za-z0-9_.:+-]")]
    private static partial Regex CodeCharPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.:{}/<>@-]{1,200}\z")]
    private static partial Regex ParamPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,100}\z")]
    private static partial Regex ModuleKeyPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,20}\z")]
    private static partial Regex RuleKindPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.:{}/-]{1,200}\z")]
    private static partial Regex RoutePattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.:|-]{1,100}\z")]
    private static partial Regex RequestIdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,100}\z")]
    private static partial Regex CheckCodePattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.+-]{0,49}\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[A-Za-z0-9]{1,64}\z")]
    private static partial Regex CommitPattern();
}
