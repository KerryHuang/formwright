namespace DynamicModules.Application.Dynamic.OpsService.Center;

/// <summary>
/// 對廠商維運中心的 HTTP client（O3 設計 §12.1）。實作在 WebAPI（<c>Ops/OpsCenterHttpClient.cs</c>）：具名 HttpClient <c>opsCenter</c>、
/// 逾時 15 秒、不跟隨轉址、不帶 cookie、User-Agent 固定 <c>Formwright/{version}</c>；網址只收 https（Development 另允許本機 http）。
/// 測試用替身回指定的狀態碼。
/// </summary>
public interface IOpsCenterClient
{
    /// <summary>部署設定 <c>OpsCenter:PublicUrl</c> 有合法值；沒有時匿名回報與新版本查詢都不送。</summary>
    bool PublicConfigured { get; }

    /// <summary>部署標籤（<c>OpsCenter:Label</c>）：<c>demo</c>、<c>dev</c>、<c>test</c> 或 null（客戶安裝）。</summary>
    string? Label { get; }

    /// <summary><c>GET /v1/releases</c>：不帶任何查詢參數與識別資料（§8.2）。</summary>
    Task<OpsCenterReply> GetReleasesAsync(CancellationToken ct);

    /// <summary><c>POST /v1/telemetry</c>：body 原文照送（呼叫端已先寫進送出紀錄）。</summary>
    Task<OpsCenterReply> PostTelemetryAsync(string json, CancellationToken ct);

    /// <summary>
    /// 雲端推送的部署設定齊全（o3c，§5.1）：<c>OpsCenter:IngestUrl</c> 合法、<c>OpsCenter:PushKeyId</c> 與 <c>OpsCenter:PushKey</c> 都有合法值，
    /// 而且 <c>Ops:Edition</c>＝<c>Cloud</c>（地端即使設了金鑰也一律不推）。
    /// </summary>
    bool PushConfigured { get; }

    /// <summary>推送金鑰編號（不是機密，監控頁顯示用）；沒設定時 null。金鑰本身不經這個介面外露。</summary>
    string? PushKeyId { get; }

    /// <summary>
    /// <c>POST {IngestUrl}/v1/push</c>：以推送金鑰簽章（<c>OpsCenterSignature</c>，時間戳取應用程式時鐘），body 原文照送。
    /// 回應的 <c>X-FW-Server-Time</c> 放在 <see cref="OpsCenterReply.ServerTime"/>（時鐘差，§5.5）。
    /// </summary>
    Task<OpsCenterReply> PostPushAsync(string json, CancellationToken ct);
}

/// <summary>
/// 一次呼叫的結果。<see cref="Status"/> 為 null 表示沒有回應（<see cref="Failure"/> 是 <c>networkError</c> 或 <c>timeout</c>）；
/// <see cref="Body"/> 最多讀 64 KB；<see cref="RetryAfter"/> 是 <c>Retry-After</c> 標頭的秒數。
/// </summary>
/// <see cref="ServerTime"/> 是 <c>X-FW-Server-Time</c>（Unix 秒，雲端推送被拒 <c>clockSkew</c> 時才有）；<see cref="SentTimestamp"/> 是這次簽章用的時間戳。
public sealed record OpsCenterReply(int? Status, string? Body, TimeSpan? RetryAfter, string? Failure, int DurationMs, long? ServerTime = null,
    long? SentTimestamp = null)
{
    public const string NetworkError = "networkError", Timeout = "timeout";
}

/// <summary>執行環境（回報的 <c>runtime</c>，§7.2）：作業系統與是否在容器裡；由 WebAPI 依 <c>RuntimeInformation</c> 提供。</summary>
public interface IRuntimeFacts
{
    /// <summary><c>windows</c>、<c>linux</c>、<c>macos</c>、<c>other</c>。</summary>
    string Os { get; }

    /// <summary><c>DOTNET_RUNNING_IN_CONTAINER</c> 為 true。</summary>
    bool Container { get; }
}

/// <summary>維運中心相關的系統設定鍵（<c>Dynamic_SystemSetting</c>，§12.3；不改表）。</summary>
public static class OpsCenterKeys
{
    public const string InstallationId = "opsCenter.installationId";
    /// <summary>同意狀態：<c>wizard</c>（精靈問過）、<c>demo</c>（Demo 種子）、或等待期通知的發出時間（ISO 8601 UTC）。</summary>
    public const string TelemetryConsent = "opsCenter.telemetryConsent";
    /// <summary>匿名回報水位：<c>{ISO 時間}#{事件 Id}</c>（<see cref="TelemetryCursor"/>）；舊格式只有時間。</summary>
    public const string TelemetryReportedThrough = "opsCenter.telemetryReportedThroughUtc";
    /// <summary>最新版本（JSON：version、publishedUtc、notesUrl、security、checkedUtc）；沒有比目前新的版本時移除。</summary>
    public const string LatestRelease = "opsCenter.latestRelease";
    /// <summary>寫入 <see cref="LatestRelease"/> 的那次查詢（送出紀錄 Id）；比它早送出的查詢結果不覆蓋（審查 M7：回應亂序）。</summary>
    public const string LatestReleaseSeq = "opsCenter.latestReleaseSeq";
    /// <summary>已發過站內通知的最高版本：只有比它新的版本才通知（每個新版本只通知一次，亂序的舊結果不重發）。</summary>
    public const string NotifiedVersion = "opsCenter.notifiedVersion";
    /// <summary>維運中心回 429／503 時的 Retry-After（UTC）；之前的輪次不送回報（新版本照查）。</summary>
    public const string RetryAfter = "opsCenter.retryAfterUtc";

    /// <summary>雲端推送（o3c，§5.5）：最近一次成功的時間（ISO 8601 UTC）。處理者標示「已回報廠商」看它（§12.5）。</summary>
    public const string LastPushUtc = "opsCenter.lastPushUtc";
    /// <summary>最近一次推送的結果代碼（<c>accepted</c>、<c>unchanged</c>、<c>clockSkew</c>、<c>keyRevoked</c>…）。</summary>
    public const string LastPushResult = "opsCenter.lastPushResult";
    /// <summary>最近一次推送失敗（JSON：code、atUtc、httpStatus、skewSeconds）；成功不清掉，監控頁顯示「最近失敗」。</summary>
    public const string LastPushFailure = "opsCenter.lastPushFailure";
    /// <summary>結案事件的推送水位：<c>{ISO 時間}#{事件 Id}</c>（<see cref="TelemetryCursor"/> 同格式，依 ResolvedUtc、Id）。</summary>
    public const string PushedThrough = "opsCenter.pushedThroughUtc";
    /// <summary>最近一份寫進「最近送出內容」的快照摘要（快照雜湊加結案清單）：一樣的就不再記，避免每分鐘一列（§5.5）。</summary>
    public const string PushLoggedDigest = "opsCenter.pushLoggedDigest";

    public const string ConsentWizard = "wizard", ConsentDemo = "demo";
}

/// <summary>站內通知的種類與標題代碼（O3 設計 §7.1、§8.3）。</summary>
public static class OpsCenterNotices
{
    /// <summary>新版本：DataJson 帶 titleKey <see cref="UpdateTitle"/>、params version、security。</summary>
    public const string UpdateTitle = "ops.title.updateAvailable";
    /// <summary>升級上來的安裝第一次送回報前的說明：params hours。</summary>
    public const string ConsentTitle = "ops.title.telemetryNotice";
    public const string SourceType = "opsCenter";
    /// <summary>通知連到監控頁的維運中心分頁。</summary>
    public const string Link = "/system/ops?tab=center";
}
