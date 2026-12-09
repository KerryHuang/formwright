using DynamicModules.Application.Dynamic.OpsService;
using DynamicModules.Application.Dynamic.OpsService.Center;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DynamicModules.WebAPITests.Ops;

/// <summary>維運中心 client 的替身（O3 設計 §12.1「測試用替身回指定的狀態碼」）：記下每次呼叫，回應由測試指定。</summary>
internal sealed class FakeOpsCenterClient : IOpsCenterClient
{
    private readonly object _sync = new();

    public bool PublicConfigured { get; set; } = true;
    public string? Label { get; set; }
    public Func<OpsCenterReply> Releases { get; set; } = () => Reply(200, ReleasesJson());
    public Func<string, OpsCenterReply> Telemetry { get; set; } = _ => Reply(202, """{"accepted":1}""");

    public bool PushConfigured { get; set; } = true;
    public string? PushKeyId { get; set; } = "c-test-k1";
    public Func<string, OpsCenterReply> Push { get; set; } = _ => Reply(200, """{"code":"accepted"}""");
    public List<string> Pushed { get; } = [];

    public Task<OpsCenterReply> PostPushAsync(string json, CancellationToken ct)
    {
        lock (_sync) Pushed.Add(json);
        return Task.FromResult(Push(json));
    }

    public List<string> Posted { get; } = [];
    public int ReleaseCalls { get; private set; }

    public Task<OpsCenterReply> GetReleasesAsync(CancellationToken ct)
    {
        lock (_sync) ReleaseCalls++;
        return Task.FromResult(Releases());
    }

    public Task<OpsCenterReply> PostTelemetryAsync(string json, CancellationToken ct)
    {
        lock (_sync) Posted.Add(json);
        return Task.FromResult(Telemetry(json));
    }

    public static OpsCenterReply Reply(int status, string? body = null, TimeSpan? retryAfter = null) => new(status, body, retryAfter, null, 12);

    public static string ReleasesJson(params (string Version, bool Security)[] releases) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            schema = "fw.releases.v1",
            releases = releases.Select(r => new
            {
                version = r.Version, publishedUtc = "2026-12-01T02:00:00Z", security = r.Security,
                notesUrl = $"https://example.test/releases/v{r.Version}",
            }),
        });
}

internal sealed class FakeOpsEnvironment(string version, string edition = "OnPrem") : IOpsEnvironment
{
    public string Version { get; set; } = version;
    public string Commit => "abc1234";
    public string BuiltAt => "2026-12-01T00:00:00Z";
    public string Edition { get; set; } = edition;
}

internal static class OpsCenterKit
{
    public const string CenterBase = "/api/v3/dynamic/system/ops/center";

    /// <summary>換掉維運中心 client 與版本／版別（要在第一次用到 host 之前呼叫）。</summary>
    public static T WithOpsCenter<T>(this T app, FakeOpsCenterClient client, FakeOpsEnvironment env) where T : TestApp
    {
        app.ExtraServices = s =>
        {
            s.RemoveAll<IOpsCenterClient>();
            s.AddSingleton<IOpsCenterClient>(client);
            s.RemoveAll<IOpsEnvironment>();
            s.AddSingleton<IOpsEnvironment>(env);
        };
        return app;
    }

    /// <summary>跑一輪 <c>ops.telemetry</c> 的內容（不經排程器；排程器本身另有測試）。</summary>
    public static async Task RunRound(TestApp app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OpsCenterTelemetry>().RunRoundAsync(() => null, CancellationToken.None);
    }
}
