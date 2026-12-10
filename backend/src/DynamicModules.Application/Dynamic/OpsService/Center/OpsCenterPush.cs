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
        var watermark = TelemetryCursor.Parse(await settings.GetValueAsync(OpsCenterKeys.PushedThrough, ct));
        // 結案清單只取「結案時間早於組快照時間減緩衝」的：結案時間在交易裡就定了，較早結案的交易可能較晚提交，
        // 水位若先越過它就永遠漏送（審查 S4）；緩衝之內的留到下一輪
        var settled = generated.AddSeconds(-ResolvedSettleSeconds);
        // 第一次推送沒有水位：之前結案的事件維運中心本來就不知道，不送；水位從緩衝起點開始
        var from = watermark ?? new TelemetryCursor(settled, long.MaxValue);
        // 未結、結案清單、待送數一次讀出（複審 r4 M1）：分開讀時，中間有事件結案或回歸重開，可能兩邊都沒有它、待送數也少算，被判成消失
        var rows = PushSnapshot.Split(await incidents.ListForPushAsync(from.Utc, from.Id, ct), settled, firstPush: watermark is null);
        var unresolved = rows.Unresolved;
        var resolved = rows.Resolved;
        var states = await monitor.StatesAsync(unresolved, ct);
        // 推送間隔隨快照送出：維運中心據此放寬這個實例的中斷門檻（§6.3，o3c r2 審查 S2）
        var interval = await policy.IntAsync(PolicyCatalog.OpsCenterPushMinutes, ct);
        var built = PushSnapshot.Build(generated, new PushSnapshot.Instance(env.Version, env.Commit, database.Provider, interval),
            OpsMonitorReader.Overall(states.Select(s => s.Status)), states.Select(s => (s.Code, s.Status)).ToList(), unresolved, resolved,
            resolvedBacklog: rows.Backlog);
        var through = resolved.Count > 0 ? built.Through : watermark is null ? new TelemetryCursor(settled, long.MaxValue) : null;

        if (OpsCenterSchemas.PushError(built.Json) is { } localError)
        {
            // 組不出合格的快照（不該發生）：不送、開產品缺陷事件，下一輪再組（事件內容變了就可能恢復）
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
/// 事件快照 <c>fw.push.v1</c> 的組裝（O3 設計 §5.2，白名單寫死）：只放契約列的欄位，任何欄位不合格式就換成安全值或丟掉；
/// 不送正規化訊息、樣本、呼叫框、通知、稽核。<c>titleParams</c> 只留契約列的鍵（單一來源是 schema，<see cref="OpsCenterSchemas.PushTitleParams"/>）。
/// 未結事件依嚴重度、最近發生取前 200 件，其餘（含組不出合格內容的）算進 <c>openTruncated</c>，維運中心就不會把它們判成消失。
/// </summary>
public static partial class PushSnapshot
{
    /// <summary>快照的件數上限（技術限制，§5.2、§17）。</summary>
    public const int MaxOpen = 200, MaxResolved = 200, MaxChecks = 100;

    /// <summary>
    /// 按位元組截斷時留的餘裕（技術限制，§17）：預算是 <see cref="OpsCenterSchemas.PushMaxBytes"/> 減這個值，
    /// 吸收 <c>openTruncated</c> 位數等估算差；組完仍超過上限時逐件再丟，保證送出的 body 不超過上限。
    /// </summary>
    public const int ByteMargin = 1024;

    public const string Schema = "fw.push.v1";

    /// <summary>一輪要用的事件：未結（依 Id）、這一輪的結案清單（已過緩衝、依水位順序最多 <see cref="MaxResolved"/> 件）、水位之後已結案的總數。</summary>
    public sealed record Rows(IReadOnlyList<OpsIncident> Unresolved, IReadOnlyList<OpsIncident> Resolved, int Backlog);

    /// <summary>
    /// 把同一個查詢的結果（<see cref="IOpsIncidentRepository.ListForPushAsync"/>）切成三份（複審 r4 M1）：待送數由同一份結果算，
    /// 不再是「另一次 COUNT − 清單長度」，不會因為兩次讀取之間有事件重開而少算。第一次推送不送結案（水位從緩衝起點開始）。
    /// </summary>
    public static Rows Split(IReadOnlyList<OpsIncident> rows, DateTime settledUtc, bool firstPush)
    {
        var unresolved = rows.Where(i => i.Status != IncidentStatus.Resolved).OrderBy(i => i.Id).ToList();
        var backlog = rows.Where(i => i.Status == IncidentStatus.Resolved && i.ResolvedUtc is not null)
            .OrderBy(i => i.ResolvedUtc).ThenBy(i => i.Id).ToList();
        List<OpsIncident> resolved = firstPush ? [] : backlog.TakeWhile(i => i.ResolvedUtc < settledUtc).Take(MaxResolved).ToList();
        return new Rows(unresolved, resolved, backlog.Count);
    }

    /// <summary>實例資訊；<see cref="PushIntervalMinutes"/> 是政策「事件推送間隔」目前的值（契約範圍 1–1440，超出就夾到範圍內）。</summary>
    public sealed record Instance(string Version, string Commit, string Database, int PushIntervalMinutes);

    /// <summary>組好的快照：原文、雜湊、放進去的未結件數、結案清單放到哪裡（成功後水位推進到這裡）。</summary>
    public sealed record Built(string Json, string Hash, int OpenCount, int Truncated, TelemetryCursor? Through);

    private static readonly HashSet<string> CheckStatuses = new(StringComparer.Ordinal)
        { "ok", "warning", "critical", "error", "notConfigured", "notApplicable", "pending" };

    private sealed record ResolvedItem(
        [property: JsonPropertyName("fingerprint")] string Fingerprint,
        [property: JsonPropertyName("resolvedUtc")] string ResolvedUtc,
        [property: JsonPropertyName("reason")] string Reason);

    /// <summary>
    /// 組快照（§5.2）。件數之外再按 UTF-8 位元組截斷（M1 r2）：未結事件依嚴重度、最近發生排序後從尾端丟，丟掉的算進 <c>openTruncated</c>；
    /// 結案清單先保留最多四分之一的預算（事件多時也送得出結案，不會一直被未結事件擠掉），只取前段，水位只推進到實際放進去的最後一件。
    /// <paramref name="resolvedBacklog"/> 是水位之後已結案的總數（含緩衝內），減掉放進去的件數就是 <c>resolvedPending</c>。
    /// </summary>
    public static Built Build(DateTime generatedUtc, Instance instance, string overall, IReadOnlyList<(string Code, string Status)> checks,
        IReadOnlyList<OpsIncident> unresolved, IReadOnlyList<OpsIncident> resolved, int? maxBytes = null, int resolvedBacklog = 0)
    {
        var limit = maxBytes ?? OpsCenterSchemas.PushMaxBytes;
        var candidates = unresolved
            .OrderByDescending(i => i.Severity).ThenByDescending(i => i.LastSeenUtc).ThenByDescending(i => i.Id)
            .Select(Item).OfType<Dictionary<string, object?>>().Take(MaxOpen).ToList();
        var health = new
        {
            overall = overall is "ok" or "warning" or "critical" ? overall : "unknown",
            checks = checks.Where(c => CheckCodePattern().IsMatch(c.Code) && CheckStatuses.Contains(c.Status))
                .Take(MaxChecks).Select(c => new { code = c.Code, status = c.Status }).ToList(),
        };
        // 結案清單只能取前段（水位是順序游標）：格式不合的不送，但仍算「處理過」，水位可以越過它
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

        string Compose(List<Dictionary<string, object?>> open, int resolvedCount, out string hash)
        {
            var truncated = unresolved.Count - open.Count;
            var pending = Math.Clamp(resolvedBacklog - resolvedCount, 0, 1_000_000_000);
            // 雜湊只算 open、health、openTruncated 與「有沒有待送的結案」（generatedUtc 與 resolved 每次都可能不同，維運中心拿雜湊判斷「沒變」，§5.4）。
            // 待送由有轉無時雜湊一定變，維運中心才會走完整比對、補做先前延後的消失判定（複審 r4 M2）；件數本身不算，否則每結案一件都算有變
            hash = Sha256(JsonSerializer.Serialize(new { open = open.Select(HashView), health, openTruncated = truncated, resolvedPending = pending > 0 }));
            return JsonSerializer.Serialize(new
            {
                schema = Schema,
                generatedUtc = Iso(generatedUtc),
                instance = inst,
                health,
                open,
                openTruncated = truncated,
                resolved = resolvedItems.Take(resolvedCount).OfType<ResolvedItem>().ToList(),
                // 還沒送的結案數（雜湊只算有沒有，不算件數）：大於 0 時維運中心不判定消失
                resolvedPending = pending,
                snapshotHash = hash,
            });
        }

        // 預算：上限 − 餘裕 − 空殼（open、resolved 都空、openTruncated 與 resolvedPending 取最大位數）；每件多一個逗號
        var budget = limit - ByteMargin - Bytes(Compose([], 0, out _));
        static int Size(object item) => JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
        var resolvedSizes = resolvedItems.Select(r => r is null ? 0 : Size(r)).ToList();
        var openSizes = candidates.Select(Size).ToList();

        var resolvedCount = Prefix(resolvedSizes, Math.Min(budget / 4, resolvedSizes.Sum()));
        var openCount = Prefix(openSizes, budget - resolvedSizes.Take(resolvedCount).Sum());
        resolvedCount = Prefix(resolvedSizes, budget - openSizes.Take(openCount).Sum());
        var open = candidates.Take(openCount).ToList();
        var json = Compose(open, resolvedCount, out var hash);
        // 估算之外的保險：仍超過就先丟結案、再丟未結，直到不超過上限
        while (Bytes(json) > limit && (resolvedCount > 0 || open.Count > 0))
        {
            if (resolvedCount > 0) resolvedCount--;
            else open.RemoveAt(open.Count - 1);
            json = Compose(open, resolvedCount, out hash);
        }

        var last = resolvedSource.Take(resolvedCount).LastOrDefault(r => r.ResolvedUtc is not null);
        return new Built(json, hash, open.Count, unresolved.Count - open.Count,
            last is null ? null : new TelemetryCursor(DateTime.SpecifyKind(last.ResolvedUtc!.Value, DateTimeKind.Utc), last.Id));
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

    /// <summary>一件未結事件；指紋或標題代碼不合格式回 null（不送、算進 openTruncated）。</summary>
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

    [GeneratedRegex("^[0-9a-f]{16}$")]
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
