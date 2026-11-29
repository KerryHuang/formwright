using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

public class ImportApiTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly HttpClient _admin = app.AsUser();

    private static MultipartFormDataContent Upload(byte[] content)
    {
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        return new MultipartFormDataContent { { file, "file", "import.csv" } };
    }

    private async Task<(string Key, string Title)> Module()
    {
        var key = await CreateModule(_admin);
        await Activate(_admin, key);
        return (key, await TitleKey(_admin, key));
    }

    [Fact]
    public async Task Import_PreviewThenCommit()
    {
        var (key, title) = await Module();
        var csv = Encoding.UTF8.GetBytes($"{title}\r\na\r\nb\r\n");

        var preview = await _admin.PostAsync($"{Base}/modules/{key}/import", Upload(csv));
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        var p = await JsonOf(preview);
        p.GetProperty("total").GetInt32().Should().Be(2);
        p.GetProperty("valid").GetInt32().Should().Be(2);
        p.GetProperty("columns")[0].GetProperty("fieldKey").GetString().Should().Be(title);
        p.GetProperty("columns")[0].TryGetProperty("ignoredReason", out _).Should().BeFalse();

        var commit = await _admin.PostAsync($"{Base}/modules/{key}/import?commit=true", Upload(csv));
        commit.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(commit)).GetProperty("created").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Import_CommitInvalidRow_400WithRowKey()
    {
        var (key, title) = await Module();

        var res = await _admin.PostAsync($"{Base}/modules/{key}/import?commit=true",
            Upload(Encoding.UTF8.GetBytes($"{title},x\r\n,1\r\n")));

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(res)).GetProperty("errors").GetProperty($"rows[2].{title}")[0].GetString().Should().Be("此欄位必填");
    }

    [Fact]
    public async Task Import_OverOneMegabyte_400File()
    {
        var (key, _) = await Module();

        var res = await _admin.PostAsync($"{Base}/modules/{key}/import", Upload(new byte[1024 * 1024 + 10]));

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(res)).GetProperty("errors").GetProperty("file")[0].GetString().Should().Be("檔案不能超過 1 MB");
    }

    // ---- 檔案大小政策（A21）與請求上限：新開 TestApp，政策值不影響這個類別的其他測試 ----

    private static Task<HttpResponseMessage> PutSystemPolicy(HttpClient c, string code, object? value) =>
        c.PutAsJsonAsync($"{Base}/system/policies/{code}", new { value });

    private static async Task<(string Key, string Title)> Module(HttpClient c)
    {
        var key = await CreateModule(c);
        await Activate(c, key);
        return (key, await TitleKey(c, key));
    }

    [Fact]
    public async Task Import_LoweredFileLimit_400WithFormattedSize()
    {
        using var app = new TestApp();
        var admin = app.AsUser();
        var (key, _) = await Module(admin);
        (await PutSystemPolicy(admin, "import.maxFileBytes", 524288)).StatusCode.Should().Be(HttpStatusCode.OK);

        var res = await admin.PostAsync($"{Base}/modules/{key}/import", Upload(new byte[600 * 1024]));

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(res)).GetProperty("errors").GetProperty("file")[0].GetString().Should().Be("檔案不能超過 0.5 MB");
    }

    [Fact]
    public async Task Import_RaisedFileLimit_AcceptsLargerBody()
    {
        using var app = new TestApp();
        var admin = app.AsUser();
        var (key, title) = await Module(admin);
        (await PutSystemPolicy(admin, "import.maxFileBytes", 3145728)).StatusCode.Should().Be(HttpStatusCode.OK);
        // 2.5 MB：1000 列、每列帶一個對不到欄位（會被略過）的長字串
        var junk = new string('x', 2600);
        var csv = Encoding.UTF8.GetBytes($"{title},junk\r\n" + string.Concat(Enumerable.Range(0, 1000).Select(i => $"r{i},{junk}\r\n")));
        csv.Length.Should().BeGreaterThan(2_500_000);

        var res = await admin.PostAsync($"{Base}/modules/{key}/import", Upload(csv));

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("valid").GetInt32().Should().Be(1000);
    }

    [Fact]
    public async Task Import_HugeBody_413BeforeReading()
    {
        using var app = new TestApp();
        var admin = app.AsUser();
        var (key, _) = await Module(admin);
        app.ResetBodyCount();

        // 出廠值 1 MB → 請求上限 2 MB＋64KB；ByteArrayContent 帶 Content-Length
        var res = await admin.PostAsync($"{Base}/modules/{key}/import", Upload(new byte[10 * 1024 * 1024]));

        res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await JsonOf(res)).GetProperty("message").GetString().Should().Be("檔案不能超過 1 MB", "訊息帶的是檔案上限政策值，不是請求上限");
        app.BodyBytesRead.Should().BeLessThan(1024 * 1024, "超過請求上限時不該把主體收進來");
    }

    /// <summary>
    /// 審查建議：沒有 Content-Length 的串流 multipart（chunked）不能靠標頭擋，要靠請求主體上限在讀到上限時停下。
    /// 測試主機（TestServer）沒有 Kestrel 的主體上限，這裡驗的是同一個過濾器設的 multipart 長度上限；Kestrel 那層要真的起 Kestrel 才測得到，這裡不涵蓋。
    /// </summary>
    [Theory]
    [InlineData("zh-TW", "檔案不能超過 1 MB")]
    [InlineData("en-US", "The file cannot be larger than 1 MB")]
    public async Task Import_HugeChunkedBody_StopsReadingAtTheLimit(string locale, string expected)
    {
        using var app = new TestApp();
        var admin = app.AsUser();
        var (key, _) = await Module(admin);
        app.ResetBodyCount();

        var file = new StreamContent(new UnknownLengthStream(10 * 1024 * 1024));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        var body = new MultipartFormDataContent { { file, "file", "import.csv" } };
        var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/modules/{key}/import") { Content = body };
        req.Headers.TransferEncodingChunked = true;
        req.Headers.Add("X-Locale", locale);

        req.Content.Headers.ContentLength.Should().BeNull("要測的是沒有 Content-Length 的請求");
        var res = await admin.SendAsync(req);

        // 讀到請求上限就停，回和有 Content-Length 時一樣的 413 訊息（票 #64）
        res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("message").GetString().Should().Be(expected);
        app.BodyBytesRead.Should().BeLessThan(2_162_688 + 64 * 1024, "出廠值的請求上限 2 MB＋64KB（2,162,688 位元組），讀到上限就停，不收完 10 MB");
    }

    /// <summary>審查建議：表單的其他限制（例如單一部分的標頭太長）不是「檔案太大」，照舊回 400。</summary>
    [Fact]
    public async Task Import_ChunkedOverlongPartHeader_IsBadRequest_NotTooLarge()
    {
        using var app = new TestApp();
        var admin = app.AsUser();
        var (key, _) = await Module(admin);

        var file = new StreamContent(new UnknownLengthStream(10));
        file.Headers.Add("X-Long", new string('a', 20_000));
        var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/modules/{key}/import") { Content = new MultipartFormDataContent { { file, "file", "import.csv" } } };
        req.Headers.TransferEncodingChunked = true;

        req.Content.Headers.ContentLength.Should().BeNull();
        var res = await admin.SendAsync(req);

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// 上一條在測試主機只驗得到 multipart 長度上限；真正的 Kestrel 主體上限由過濾器設在 IHttpMaxRequestBodySizeFeature。
    /// 這裡不起 Kestrel，直接驗：沒有 Content-Length（chunked）時過濾器照樣把那個上限壓到「兩倍檔案上限＋multipart 開銷」，
    /// 且不是靠 Content-Length 才設；Content-Length 超過時直接 413、不去動上限。
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(1024L, false)]
    [InlineData(10L * 1024 * 1024, true)]
    public async Task ImportBodyLimitFilter_SetsKestrelBodyLimit_EvenWithoutContentLength(long? contentLength, bool rejected)
    {
        const int maxFileBytes = 1_000_000;
        var feature = new FakeBodySizeFeature();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>(feature);
        http.Request.ContentLength = contentLength;
        var context = new Microsoft.AspNetCore.Mvc.Filters.ResourceExecutingContext(
            new Microsoft.AspNetCore.Mvc.ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(),
                new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()), [], []);
        var nextCalled = false;
        var filter = new DynamicModules.WebAPI.Controllers.v3.Dynamic.ImportBodyLimitFilter(new FixedReader(maxFileBytes));

        await filter.OnResourceExecutionAsync(context, () =>
        {
            nextCalled = true;
            return Task.FromResult<Microsoft.AspNetCore.Mvc.Filters.ResourceExecutedContext>(null!);
        });

        if (rejected)
        {
            nextCalled.Should().BeFalse();
            ((Microsoft.AspNetCore.Mvc.ObjectResult)context.Result!).StatusCode.Should().Be(413);
            feature.MaxRequestBodySize.Should().Be(FakeBodySizeFeature.Initial, "413 時不用再去動主體上限");
        }
        else
        {
            nextCalled.Should().BeTrue();
            context.Result.Should().BeNull();
            feature.MaxRequestBodySize.Should().Be(2L * maxFileBytes + DynamicModules.WebAPI.Controllers.v3.Dynamic.UploadGuard.MultipartOverhead);
        }
    }

    private sealed class FakeBodySizeFeature : Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature
    {
        public const long Initial = 30_000_000;
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; } = Initial;
    }

    private sealed class FixedReader(int value) : DynamicModules.Application.Dynamic.PolicyService.IPolicyReader
    {
        public Task<DynamicModules.Application.Dynamic.PolicyService.PolicyResolution> ResolveAsync(DynamicModules.Domain.Policies.PolicyDefinition def, long? moduleId, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> IntAsync(DynamicModules.Domain.Policies.PolicyDefinition def, long? moduleId, CancellationToken ct) => Task.FromResult(value);
        public Task<bool> BoolAsync(DynamicModules.Domain.Policies.PolicyDefinition def, long? moduleId, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> ChoiceAsync(DynamicModules.Domain.Policies.PolicyDefinition def, long? moduleId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListAsync(DynamicModules.Domain.Policies.PolicyDefinition def, long? moduleId, CancellationToken ct) => throw new NotSupportedException();
        public void Invalidate() { }
    }

    /// <summary>長度未知（不能 seek）的資料流，讓 HttpClient 算不出 Content-Length。</summary>
    private sealed class UnknownLengthStream(long total) : Stream
    {
        private long _left = total;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, _left);
            buffer.AsSpan(offset, n).Fill((byte)'x');
            _left -= n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Import_NoFile_400File()
    {
        var (key, _) = await Module();

        // 表單裡沒有 file 欄位
        var res = await _admin.PostAsync($"{Base}/modules/{key}/import",
            new MultipartFormDataContent { { new StringContent("x"), "other" } });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(res)).GetProperty("errors").GetProperty("file")[0].GetString().Should().Be("請選擇檔案");
    }
}
