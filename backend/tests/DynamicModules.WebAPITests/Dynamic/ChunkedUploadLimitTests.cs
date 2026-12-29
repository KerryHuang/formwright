using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 收檔案的三個入口（記錄附件、留言附件、語系包）收到超大主體時回 413 與同一句說明（#582）：有 Content-Length、chunked 都一樣，chunked 讀到上限就停。
/// 測試主機沒有 Kestrel 的主體上限；<c>kestrel</c> 為真時用中介軟體照 <see cref="IHttpMaxRequestBodySizeFeature"/> 丟同一種例外。
/// </summary>
public sealed class ChunkedUploadLimitTests : IDisposable
{
    private const int Mb = 1024 * 1024;
    private const int Huge = 12 * Mb;
    private readonly TestApp _app = new();

    public ChunkedUploadLimitTests() => _app.Settings["Attachments:MaxBytes"] = Mb.ToString();

    public void Dispose() => _app.Dispose();

    public static TheoryData<string, bool, bool, string, string> Entries()
    {
        var data = new TheoryData<string, bool, bool, string, string>();
        // #592 驗收 1：留言超過的是「合計」，不是單檔，要有自己的說明
        data.Add("comment", false, false, "zh-TW", "一次上傳的附件合計不能超過 5 MB（最多 5 個檔，每個 1 MB）");
        data.Add("comment", true, false, "zh-TW", "一次上傳的附件合計不能超過 5 MB（最多 5 個檔，每個 1 MB）");
        data.Add("comment", true, true, "zh-TW", "一次上傳的附件合計不能超過 5 MB（最多 5 個檔，每個 1 MB）");
        data.Add("comment", true, false, "en-US", "Attachments sent at once cannot exceed 5 MB in total (up to 5 files, 1 MB each)");
        foreach (var entry in new[] { "record", "pack" })
        {
            data.Add(entry, false, false, "zh-TW", "檔案不能超過 1 MB");
            data.Add(entry, true, false, "zh-TW", "檔案不能超過 1 MB");
            data.Add(entry, true, true, "zh-TW", "檔案不能超過 1 MB");
            data.Add(entry, true, false, "en-US", "The file cannot be larger than 1 MB");
        }
        return data;
    }

    [Theory]
    [InlineData(1048576, "1")]
    [InlineData(524288, "0.5")]
    [InlineData(2048, "0.001953")]
    public void Limit_IsNeverShownAsZero(long bytes, string shown) =>
        Application.Dynamic.ImportService.ImportMessages.FileTooLarge(bytes).Args.Should().Equal(shown);

    [Theory]
    [MemberData(nameof(Entries))]
    public async Task HugeBody_413WithTheSameMessage_StopsAtTheLimit(string entry, bool chunked, bool kestrel, string locale, string expected)
    {
        if (kestrel) _app.ExtraServices = s => s.AddSingleton<IStartupFilter>(new KestrelBodyLimit());
        var admin = _app.AsUser();
        var url = await UrlOf(entry, admin);
        _app.ResetBodyCount();

        var res = await admin.SendAsync(Request(entry, url, Huge, chunked, locale));

        res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("message").GetString().Should().Be(expected);
        _app.BodyBytesRead.Should().BeLessThan(Huge / 2);
        DiskFiles().Should().BeEmpty();
    }

    /// <summary>#592 驗收 2：積木包與範本匯入超限回 413 與共用的說明，有 Content-Length、chunked 都一樣。</summary>
    [Theory]
    [InlineData("apps/packages/import", false, "zh-TW", "檔案不能超過 1 MB")]
    [InlineData("apps/packages/import", true, "en-US", "The file cannot be larger than 1 MB")]
    [InlineData("templates/import", false, "zh-TW", "檔案不能超過 1 MB")]
    [InlineData("templates/import", true, "zh-TW", "檔案不能超過 1 MB")]
    public async Task HugeJsonImport_413WithMessage(string path, bool chunked, string locale, string expected)
    {
        var admin = _app.AsUser();
        _app.ResetBodyCount();
        var res = await admin.SendAsync(JsonImport(path, Huge, chunked, locale));

        res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("message").GetString().Should().Be(expected);
        _app.BodyBytesRead.Should().BeLessThan(Huge / 2);
    }

    /// <summary>上限內的 chunked 匯入照舊交給處理器（內容不是合法檔案：400）。</summary>
    [Theory]
    [InlineData("apps/packages/import")]
    [InlineData("templates/import")]
    public async Task ChunkedJsonImport_WithinTheLimit_ReachesTheHandler(string path)
    {
        var res = await _app.AsUser().SendAsync(JsonImport(path, 1000, chunked: true, "zh-TW"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
    }

    /// <summary>#592 驗收 4：前端選檔時的上限由 GET /me 帶出。</summary>
    [Fact]
    public async Task Me_Limits_CarryJsonImportLimits()
    {
        var limits = (await JsonOf(await _app.AsUser().GetAsync($"{Base}/me"))).GetProperty("limits");
        limits.GetProperty("appPackageBytes").GetInt32().Should().Be(Mb);
        limits.GetProperty("templateBytes").GetInt32().Should().Be(Mb);
    }

    private static HttpRequestMessage JsonImport(string path, int size, bool chunked, string locale)
    {
        HttpContent body = chunked ? new ChunkedContent(size) : new ByteArrayContent(new byte[size]);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/{path}") { Content = body };
        req.Headers.TransferEncodingChunked = chunked;
        req.Headers.Add("X-Locale", locale);
        return req;
    }

    [Theory]
    [InlineData("record", HttpStatusCode.Created)]
    [InlineData("comment", HttpStatusCode.Created)]
    [InlineData("pack", HttpStatusCode.BadRequest)] // 內容不是語系包：照舊由處理器回格式錯誤
    public async Task ChunkedBody_WithinTheLimit_BehavesAsBefore(string entry, HttpStatusCode expected)
    {
        var admin = _app.AsUser();
        var res = await admin.SendAsync(Request(entry, await UrlOf(entry, admin), 1000, chunked: true, "zh-TW"));
        res.StatusCode.Should().Be(expected, await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("record")]
    [InlineData("comment")]
    public async Task ChunkedOverlongPartHeader_IsStillBadRequest(string entry)
    {
        var admin = _app.AsUser();
        var req = Request(entry, await UrlOf(entry, admin), 10, chunked: true, "zh-TW", new string('a', 20_000));
        (await admin.SendAsync(req)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        DiskFiles().Should().BeEmpty();
    }

    /// <summary>先讀表單是在資格檢查之後：看不到這筆的人照舊拿 404，主體不收。</summary>
    [Fact]
    public async Task ChunkedBody_WithoutAccess_404WithoutReadingTheBody()
    {
        var url = await UrlOf("record", _app.AsUser());
        var other = _app.AsUser("sales01");
        _app.ResetBodyCount();
        (await other.SendAsync(Request("record", url, Huge, chunked: true, "zh-TW"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _app.BodyBytesRead.Should().BeLessThan(Mb);
    }

    private string[] DiskFiles() =>
        Directory.Exists(_app.AttachmentRoot) ? Directory.GetFiles(_app.AttachmentRoot, "*", SearchOption.AllDirectories) : [];

    private static async Task<string> UrlOf(string entry, HttpClient admin)
    {
        switch (entry)
        {
            case "record":
                var module = await CreateModule(admin);
                var field = await AddField(admin, module, "attachment");
                await Activate(admin, module);
                var values = new Dictionary<string, object> { [await TitleKey(admin, module)] = "t" };
                var record = await JsonOf(await admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values }));
                return $"{Base}/records/{record.GetProperty("id").GetInt64()}/attachments/{field.Id}";
            case "comment":
                var task = await JsonOf(await admin.PostAsJsonAsync($"{Base}/tasks", new { title = "設計稿修改" }));
                return $"{Base}/tasks/{task.GetProperty("id").GetInt64()}/comments";
            default:
                (await admin.PutAsJsonAsync($"{Base}/system/policies/locale.packMaxBytes", new { value = Mb })).EnsureSuccessStatusCode();
                return $"{Base}/i18n/packs/preview";
        }
    }

    private static HttpRequestMessage Request(string entry, string url, int size, bool chunked, string locale, string? partHeader = null)
    {
        HttpContent file = chunked ? new ChunkedContent(size) : new ByteArrayContent(new byte[size]);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (partHeader is not null) file.Headers.Add("X-Long", partHeader);
        var body = entry == "pack" ? file : new MultipartFormDataContent { { file, entry == "record" ? "file" : "files", "a.txt" } };
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = body };
        req.Headers.TransferEncodingChunked = chunked;
        req.Headers.Add("X-Locale", locale);
        (req.Content.Headers.ContentLength is null).Should().Be(chunked, "chunked 的請求不能有 Content-Length");
        return req;
    }

    /// <summary>不回報長度的內容，HttpClient 會以 chunked 送出。</summary>
    private sealed class ChunkedContent(int size) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var chunk = new byte[64 * 1024];
            for (var left = size; left > 0; left -= chunk.Length) await stream.WriteAsync(chunk.AsMemory(0, Math.Min(left, chunk.Length)));
        }

        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private sealed class KestrelBodyLimit : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => builder =>
        {
            builder.Use(async (http, run) =>
            {
                var limit = new Limit();
                http.Features.Set<IHttpMaxRequestBodySizeFeature>(limit);
                http.Request.Body = new LimitedStream(http.Request.Body, limit);
                await run();
            });
            next(builder);
        };

        private sealed class Limit : IHttpMaxRequestBodySizeFeature
        {
            public bool IsReadOnly => false;
            public long? MaxRequestBodySize { get; set; } = 30_000_000;
        }

        private sealed class LimitedStream(Stream inner, Limit limit) : Stream
        {
            private long _read;

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                var n = await inner.ReadAsync(buffer, ct);
                if ((_read += n) > limit.MaxRequestBodySize)
                    throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge);
                return n;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
