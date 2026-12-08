using System.Net;
using DynamicModules.Application.Dynamic.OpsService.Center;
using DynamicModules.WebAPI.Ops;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DynamicModules.WebAPITests.Ops;

/// <summary>
/// 對維運中心的 HTTP client（O3 設計 §12.1、O3-AC21）：網址只收 https（Development 另允許本機 http）、標籤只收三種、
/// 版本查詢不帶查詢字串與自訂標頭（只有固定的 User-Agent）、網路錯誤不丟例外、body 只讀 64 KB、Retry-After 解析。
/// </summary>
public class OpsCenterHttpClientTests
{
    private sealed class Capture(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class Host(string env) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = env;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static (IOpsCenterClient Client, ServiceProvider Services) Build(Dictionary<string, string?> config, Capture? capture = null,
        string env = "Production")
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(config).Build());
        services.AddSingleton<IHostEnvironment>(new Host(env));
        services.AddLogging();
        OpsCenterHttpClient.Register(services);
        if (capture is not null) services.AddHttpClient(OpsCenterOptions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => capture);
        var sp = services.BuildServiceProvider();
        return (sp.GetRequiredService<IOpsCenterClient>(), sp);
    }

    [Theory]
    [InlineData("https://ops.example.test", "Production", true)]
    [InlineData("http://ops.example.test", "Production", false)]
    [InlineData("http://localhost:8787", "Production", false)]
    [InlineData("http://localhost:8787", "Development", true)]
    [InlineData("http://127.0.0.1:8787", "Development", true)]
    [InlineData("http://ops.example.test", "Development", false)]
    [InlineData("https://user:pass@ops.example.test", "Production", false)]
    [InlineData("ftp://ops.example.test", "Production", false)]
    [InlineData("not a url", "Production", false)]
    [InlineData("", "Production", false)]
    public void PublicUrl_Validation(string url, string env, bool configured)
    {
        var (client, sp) = Build(new() { ["OpsCenter:PublicUrl"] = url }, env: env);
        using (sp) client.PublicConfigured.Should().Be(configured);
    }

    [Theory]
    [InlineData("demo", "demo")]
    [InlineData("dev", "dev")]
    [InlineData("test", "test")]
    [InlineData("customer", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Label_OnlyThreeValues(string? label, string? expected)
    {
        var (client, sp) = Build(new() { ["OpsCenter:Label"] = label });
        using (sp) client.Label.Should().Be(expected);
    }

    [Fact]
    public async Task Releases_NoQueryNoCustomHeaders_AC21()
    {
        var capture = new Capture(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"schema":"fw.releases.v1","releases":[]}""") });
        var (client, sp) = Build(new() { ["OpsCenter:PublicUrl"] = "https://ops.example.test/base/ignored" }, capture);
        using (sp)
        {
            var reply = await client.GetReleasesAsync(CancellationToken.None);
            reply.Status.Should().Be(200);
            reply.Body.Should().Contain("fw.releases.v1");
            var req = capture.Requests.Should().ContainSingle().Subject;
            req.Method.Should().Be(HttpMethod.Get);
            req.RequestUri!.ToString().Should().Be("https://ops.example.test/v1/releases");
            req.RequestUri.Query.Should().BeEmpty();
            req.Headers.Select(h => h.Key).Should().Equal("User-Agent");
            req.Headers.UserAgent.ToString().Should().StartWith("Formwright/");
        }
    }

    [Fact]
    public async Task Telemetry_PostsBodyAsIs_ParsesRetryAfter()
    {
        string? body = null;
        var capture = new Capture(r =>
        {
            body = r.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            var res = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("""{"code":"rateLimited"}""") };
            res.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            return res;
        });
        var (client, sp) = Build(new() { ["OpsCenter:PublicUrl"] = "https://ops.example.test" }, capture);
        using (sp)
        {
            var reply = await client.PostTelemetryAsync("""{"a":1}""", CancellationToken.None);
            body.Should().Be("""{"a":1}""");
            capture.Requests.Single().RequestUri!.AbsolutePath.Should().Be("/v1/telemetry");
            capture.Requests.Single().Content!.Headers.ContentType!.MediaType.Should().Be("application/json");
            reply.Status.Should().Be(429);
            reply.RetryAfter.Should().Be(TimeSpan.FromSeconds(60));
        }
    }

    [Fact]
    public async Task NetworkError_NoException()
    {
        var capture = new Capture(_ => throw new HttpRequestException("連不上"));
        var (client, sp) = Build(new() { ["OpsCenter:PublicUrl"] = "https://ops.example.test" }, capture);
        using (sp)
        {
            var reply = await client.GetReleasesAsync(CancellationToken.None);
            reply.Status.Should().BeNull();
            reply.Failure.Should().Be(OpsCenterReply.NetworkError);
        }
    }

    [Fact]
    public async Task Body_ReadAtMost64KB()
    {
        var capture = new Capture(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', 200_000)) });
        var (client, sp) = Build(new() { ["OpsCenter:PublicUrl"] = "https://ops.example.test" }, capture);
        using (sp) (await client.GetReleasesAsync(CancellationToken.None)).Body!.Length.Should().Be(64 * 1024);
    }

    [Fact]
    public void InvalidUrl_LogsWarning()
    {
        var logs = new TestLogSink();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpsCenter:PublicUrl"] = "http://ops.example.test", ["OpsCenter:Label"] = "customer",
        }).Build());
        services.AddSingleton<IHostEnvironment>(new Host("Production"));
        services.AddLogging(b => b.AddProvider(logs));
        OpsCenterHttpClient.Register(services);
        using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<IOpsCenterClient>().PublicConfigured.Should().BeFalse();
        logs.Records.Where(r => r.Level == LogLevel.Warning).Should().HaveCount(2);
    }
}
