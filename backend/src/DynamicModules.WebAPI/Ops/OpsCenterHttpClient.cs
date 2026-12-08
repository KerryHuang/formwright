using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using DynamicModules.Application.Dynamic.OpsService.Center;

namespace DynamicModules.WebAPI.Ops;

/// <summary>
/// 部署設定 <c>OpsCenter:*</c>（O3 設計 §12.1）：網址只收 https，Development 另允許 <c>http://localhost</c> 與 <c>http://127.0.0.1</c>
/// （本機 <c>wrangler dev</c>）；不合規定的網址記 Warning、當作未設定。<c>Label</c> 只收 demo、dev、test，其他值記 Warning 當作無。
/// </summary>
public sealed class OpsCenterOptions
{
    public const string HttpClientName = "opsCenter";
    /// <summary>逾時（技術限制，§17）。</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public Uri? PublicUrl { get; }
    public string? Label { get; }

    public OpsCenterOptions(IConfiguration config, IHostEnvironment host, ILogger<OpsCenterOptions> logger)
    {
        PublicUrl = Validate(config["OpsCenter:PublicUrl"], host.IsDevelopment(), "OpsCenter:PublicUrl", logger);
        var label = config["OpsCenter:Label"];
        Label = label is "demo" or "dev" or "test" ? label : null;
        if (!string.IsNullOrEmpty(label) && Label is null)
            logger.LogWarning("OpsCenter:Label 只接受 demo、dev、test，收到其他值，當作沒有標籤（客戶安裝）");
    }

    internal static Uri? Validate(string? raw, bool development, string key, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) && string.IsNullOrEmpty(uri.UserInfo)
            && (uri.Scheme == Uri.UriSchemeHttps || (development && uri.Scheme == Uri.UriSchemeHttp && uri.Host is "localhost" or "127.0.0.1")))
            return uri;
        logger.LogWarning("{Key} 必須是 https 網址（開發環境另允許本機 http），目前的值不合規定，維運中心功能當作未設定", key);
        return null;
    }
}

/// <summary>
/// <see cref="IOpsCenterClient"/> 的實作：具名 HttpClient <c>opsCenter</c>（不跟隨轉址、不帶 cookie、固定 User-Agent），
/// 版本查詢不帶任何查詢參數與自訂標頭（O3-AC21）。網路錯誤與逾時回 <see cref="OpsCenterReply"/>，不丟例外。
/// </summary>
public sealed class OpsCenterHttpClient(IHttpClientFactory factory, OpsCenterOptions options) : IOpsCenterClient
{
    /// <summary>回應 body 最多讀多少（技術限制）。</summary>
    private const int MaxResponseBytes = 64 * 1024;

    public bool PublicConfigured => options.PublicUrl is not null;

    public string? Label => options.Label;

    public Task<OpsCenterReply> GetReleasesAsync(CancellationToken ct) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Get, Url(OpsCenterTelemetry.ReleasesPath)), ct);

    public Task<OpsCenterReply> PostTelemetryAsync(string json, CancellationToken ct) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Post, Url(OpsCenterTelemetry.TelemetryPath))
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        }, ct);

    private Uri Url(string path) =>
        new(options.PublicUrl ?? throw new InvalidOperationException("OpsCenter:PublicUrl 沒有設定"), path);

    private async Task<OpsCenterReply> SendAsync(Func<HttpRequestMessage> build, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(OpsCenterOptions.Timeout);
        try
        {
            using var request = build();
            using var response = await factory.CreateClient(OpsCenterOptions.HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var body = await ReadAsync(response, timeout.Token);
            return new OpsCenterReply((int)response.StatusCode, body, RetryAfter(response), null, (int)watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new OpsCenterReply(null, null, null, OpsCenterReply.Timeout, (int)watch.ElapsedMilliseconds);
        }
        catch (HttpRequestException)
        {
            return new OpsCenterReply(null, null, null, OpsCenterReply.NetworkError, (int)watch.ElapsedMilliseconds);
        }
    }

    private static async Task<string> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxResponseBytes];
        var read = 0;
        int n;
        while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), ct)) > 0) read += n;
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter is { } ra
            ? ra.Delta ?? (ra.Date is { } at ? at - DateTimeOffset.UtcNow : null)
            : null;

    /// <summary>具名 HttpClient 的設定：不跟隨轉址（避免內容被轉送到別的主機）、不帶 cookie、User-Agent 固定。</summary>
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<OpsCenterOptions>();
        services.AddSingleton<IOpsCenterClient, OpsCenterHttpClient>();
        services.AddSingleton<IRuntimeFacts, RuntimeFacts>();
        services.AddSingleton<IProductRouteCatalog, ProductRouteCatalog>();
        services.AddSingleton<IClientAssetCatalog>(sp => new ClientAssetCatalog(sp.GetRequiredService<IWebHostEnvironment>().WebRootPath));
        services.AddHttpClient(OpsCenterOptions.HttpClientName, c =>
            {
                c.Timeout = Timeout.InfiniteTimeSpan; // 逾時由 SendAsync 自己控制，才分得出逾時與呼叫端取消
                c.DefaultRequestHeaders.UserAgent.ParseAdd($"Formwright/{BuildInfo.Version}");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
            });
    }
}

/// <summary>回報的 <c>runtime</c>（§7.2）：作業系統與是否在容器裡。</summary>
public sealed class RuntimeFacts : IRuntimeFacts
{
    public string Os { get; } =
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : "other";

    public bool Container { get; } = string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase);
}
