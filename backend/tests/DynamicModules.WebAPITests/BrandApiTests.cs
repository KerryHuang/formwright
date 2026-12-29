using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests;

/// <summary>客戶 Logo 與主色（階段 5 設計 §11、T-V40a、T-V40b）：公開讀取、只有系統管理員能寫、以內容判定檔案、清掃不刪 Logo。</summary>
public class BrandApiTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    private const string PublicLogo = $"{Base}/brand/logo";

    private static Task<HttpResponseMessage> Upload(HttpClient c, string variant, byte[] bytes, string fileName = "logo.png", string contentType = "image/png")
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return c.PostAsync($"{Base}/system/brand/logo?variant={variant}", new MultipartFormDataContent { { file, "file", fileName } });
    }

    private static Task<HttpResponseMessage> Remove(HttpClient c, string variant) => c.DeleteAsync($"{Base}/system/brand/logo?variant={variant}");

    private static Task<HttpResponseMessage> PutTheme(HttpClient c, string? primaryColor, string? siteName = null) =>
        c.PutAsJsonAsync($"{Base}/system/theme", new { mode = "system", style = "signature", siteName, primaryColor });

    private static async Task<JsonElement> Theme(HttpClient c) => await JsonOf(await c.GetAsync($"{Base}/theme"));

    private static async Task ShouldReject(HttpResponseMessage res, string message)
    {
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(res)).GetProperty("errors").GetProperty("file")[0].GetString().Should().Be(message);
    }

    private const string TypeMessage = "Logo 只接受 PNG、JPEG、WebP";
    private const string TooLargeMessage = "Logo 最大 512 KB，長邊最多 2000 像素";

    private string? Setting(string key)
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<SystemSetting>().AsNoTracking().SingleOrDefault(s => s.Key == key)?.Value;
    }

    private string[] DiskFiles() =>
        Directory.Exists(_app.AttachmentRoot) ? Directory.GetFiles(_app.AttachmentRoot, "*", SearchOption.AllDirectories) : [];

    // ---- T-V40a 檔案檢查 ----

    [Fact]
    public async Task TV40a_Svg_Returns400_BrandLogoType()
    {
        await ShouldReject(await Upload(_app.AsUser(), "light", LogoBytes.Svg(), "logo.svg", "image/svg+xml"), TypeMessage);
        Setting("brand.logoLight").Should().BeNull();
        DiskFiles().Should().BeEmpty();
    }

    /// <summary>副檔名與 Content-Type 都說是 PNG，內容不是：照內容擋。</summary>
    [Fact]
    public async Task TV40a_DisguisedAsPng_IsRejectedByContent()
    {
        await ShouldReject(await Upload(_app.AsUser(), "light", LogoBytes.Svg()), TypeMessage);
        await ShouldReject(await Upload(_app.AsUser(), "light", "<!doctype html><script>1</script>"u8.ToArray()), TypeMessage);
        await ShouldReject(await Upload(_app.AsUser(), "light", [.. LogoBytes.Png()[..8], .. LogoBytes.Svg()]), TypeMessage);
        DiskFiles().Should().BeEmpty();
    }

    [Fact]
    public async Task TV40a_600KbPng_Returns400_BrandLogoTooLarge()
    {
        await ShouldReject(await Upload(_app.AsUser(), "light", LogoBytes.Png(padding: 600 * 1024)), TooLargeMessage);
        DiskFiles().Should().BeEmpty();
    }

    [Fact]
    public async Task TV40a_LongEdge_2000Ok_2001Rejected()
    {
        (await Upload(_app.AsUser(), "light", LogoBytes.Png(2000, 10))).StatusCode.Should().Be(HttpStatusCode.OK);
        await ShouldReject(await Upload(_app.AsUser(), "light", LogoBytes.Png(2001, 10)), TooLargeMessage);
        await ShouldReject(await Upload(_app.AsUser(), "light", LogoBytes.Jpeg(10, 2001)), TooLargeMessage);
        await ShouldReject(await Upload(_app.AsUser(), "light", LogoBytes.WebpExtended(10, 10, 9000, 10)), TooLargeMessage);
    }

    /// <summary>標頭完整、沒有影像資料的檔：拒絕，原本的 Logo 還在（瀏覽器畫不出來的檔不能換掉好的）。</summary>
    [Fact]
    public async Task TV40a_HeaderOnlyImages_Rejected_OldLogoKept()
    {
        var admin = _app.AsUser();
        var good = LogoBytes.Png(50, 20);
        (await Upload(admin, "light", good)).EnsureSuccessStatusCode();
        foreach (var bad in new[] { LogoBytes.Jpeg()[..^4], LogoBytes.Jpeg()[..^2], LogoBytes.WebpHeaderOnly(), LogoBytes.WebpAnimated(10, 10, 10, 10, image: false) })
            await ShouldReject(await Upload(admin, "light", bad), TypeMessage);
        await ShouldReject(await Upload(admin, "light", LogoBytes.WebpAnimated(10, 10, 2001, 10)), TooLargeMessage);
        (await (await _app.AsUser(null).GetAsync($"{PublicLogo}?variant=light")).Content.ReadAsByteArrayAsync()).Should().Equal(good);
        DiskFiles().Should().ContainSingle();
    }

    /// <summary>附件白名單（政策 A20）拿掉 png 就不收 PNG（取交集）；其他格式照收。</summary>
    [Fact]
    public async Task A20Whitelist_Intersects()
    {
        var admin = _app.AsUser();
        (await admin.PutAsJsonAsync($"{Base}/system/policies/attachment.allowedExtensions", new { value = new[] { "webp", "pdf" } })).EnsureSuccessStatusCode();
        await ShouldReject(await Upload(admin, "light", LogoBytes.Png()), "不允許的檔案類型");
        (await Upload(admin, "light", LogoBytes.WebpLossy(), "x.png")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>主體遠超過上限：不整個收進來，回 413 與同一句說明。</summary>
    [Fact]
    public async Task HugeBody_Returns413_WithoutReadingIt()
    {
        var admin = _app.AsUser();
        (await admin.GetAsync($"{Base}/me")).EnsureSuccessStatusCode();
        _app.ResetBodyCount();
        var res = await Upload(admin, "light", new byte[5 * 1024 * 1024]);
        res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await JsonOf(res)).GetProperty("message").GetString().Should().Be(TooLargeMessage);
        _app.BodyBytesRead.Should().BeLessThan(1024);
    }

    /// <summary>沒有 Content-Length（chunked）的超大主體：讀到上限就停，狀態碼與訊息和有標頭時一樣。</summary>
    [Theory]
    [InlineData("zh-TW", TooLargeMessage)]
    [InlineData("en-US", "The logo can be at most 512 KB")]
    public async Task HugeChunkedBody_Returns413_StopsAtTheLimit(string locale, string expected)
    {
        var admin = _app.AsUser();
        (await admin.GetAsync($"{Base}/me")).EnsureSuccessStatusCode();
        _app.ResetBodyCount();
        var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/system/brand/logo?variant=light")
        {
            Content = new MultipartFormDataContent { { new ChunkedContent(new byte[5 * 1024 * 1024]), "file", "logo.png" } },
        };
        req.Headers.TransferEncodingChunked = true;
        req.Headers.Add("X-Locale", locale);
        req.Content.Headers.ContentLength.Should().BeNull("要測的是沒有 Content-Length 的請求");
        var res = await admin.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("message").GetString().Should().StartWith(expected);
        _app.BodyBytesRead.Should().BeLessThan(2 * 1024 * 1024);
        DiskFiles().Should().BeEmpty();
    }

    /// <summary>不回報長度的內容，HttpClient 會以 chunked 送出。</summary>
    private sealed class ChunkedContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    /// <summary>檔案寫好、設定存檔時失敗：舊 Logo 照常讀得到，新檔不留在磁碟。</summary>
    [Fact]
    public async Task SaveFails_OldLogoStillReadable_NewFileRemoved()
    {
        var fail = new FailBrandSave();
        using var app = new TestApp();
        app.Interceptors.Add(fail);
        var old = LogoBytes.Png(50, 20);
        (await Upload(app.AsUser(), "light", old)).EnsureSuccessStatusCode();
        fail.On = true;
        (await Upload(app.AsUser(), "light", LogoBytes.Png(60, 20))).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        fail.On = false;
        fail.Hits.Should().Be(1, "要真的走到存檔才失敗");
        (await (await app.AsUser(null).GetAsync($"{PublicLogo}?variant=light")).Content.ReadAsByteArrayAsync()).Should().Equal(old);
        Directory.GetFiles(app.AttachmentRoot, "*", SearchOption.AllDirectories).Should().ContainSingle();
    }

    private sealed class FailBrandSave : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool On { get; set; }
        public int Hits { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData e, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!On || !e.Context!.ChangeTracker.Entries<SystemSetting>().Any(x => x.Entity.Key == SystemSetting.BrandLogoLight)) return ValueTask.FromResult(result);
            Hits++;
            throw new InvalidOperationException("測試：設定存檔失敗");
        }
    }

    // ---- 權限 ----

    [Fact]
    public async Task Writes_NonAdmin403_BeforeReadingBody_Anonymous401()
    {
        var sales = _app.AsUser("sales01");
        (await sales.GetAsync($"{Base}/me")).EnsureSuccessStatusCode();
        _app.ResetBodyCount();
        (await Upload(sales, "light", LogoBytes.Png(padding: 300 * 1024))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _app.BodyBytesRead.Should().BeLessThan(1024, "沒有權限的人不該讓伺服器先收完檔案");
        (await Remove(sales, "light")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PutTheme(sales, "#0E7C66")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var anonymous = _app.AsUser(null);
        (await Upload(anonymous, "light", LogoBytes.Png())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Remove(anonymous, "light")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Setting("brand.logoLight").Should().BeNull();
        DiskFiles().Should().BeEmpty();
    }

    [Fact]
    public async Task DemoSite_AllWrites403_EvenForInvalidInput()
    {
        using var demo = new TestApp();
        demo.Settings["Demo:LoginEnabled"] = "true";
        var admin = demo.AsUser();
        (await Upload(admin, "light", LogoBytes.Png())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Upload(admin, "light", LogoBytes.Svg())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Remove(admin, "light")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PutTheme(admin, "nope")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UploadDisabled_Returns409_ButRemoveStillWorks()
    {
        using var app = new TestApp();
        app.Settings["Attachments:UploadEnabled"] = "false";
        (await Upload(app.AsUser(), "light", LogoBytes.Png())).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Remove(app.AsUser(), "light")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ---- T-V40b 公開讀取 ----

    [Fact]
    public async Task TV40b_Anonymous_NoLogo404_WithLogo200_ETagAndHeaders()
    {
        var anonymous = _app.AsUser(null);
        (await anonymous.GetAsync($"{PublicLogo}?variant=light")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var bytes = LogoBytes.Png(120, 40);
        // 檔名與 Content-Type 亂寫：讀取時照內容回 image/png
        (await Upload(_app.AsUser(), "light", bytes, "logo.html", "text/html")).StatusCode.Should().Be(HttpStatusCode.OK);

        var res = await anonymous.GetAsync($"{PublicLogo}?variant=light");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        (await res.Content.ReadAsByteArrayAsync()).Should().Equal(bytes);
        res.Content.Headers.ContentType!.ToString().Should().Be("image/png");
        res.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        res.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("default-src 'none'").And.Contain("sandbox");
        res.Headers.CacheControl!.Public.Should().BeTrue();
        res.Headers.CacheControl.MaxAge.Should().BeGreaterThan(TimeSpan.Zero);
        var etag = res.Headers.ETag!;
        etag.Tag.Should().NotContain(Setting("brand.logoLight")!, "附件 id 不外露");

        var again = new HttpRequestMessage(HttpMethod.Get, $"{PublicLogo}?variant=light");
        again.Headers.IfNoneMatch.Add(etag);
        (await anonymous.SendAsync(again)).StatusCode.Should().Be(HttpStatusCode.NotModified);

        (await anonymous.GetAsync($"{PublicLogo}?variant=dark")).StatusCode.Should().Be(HttpStatusCode.NotFound, "沒設深色版");
    }

    /// <summary>公開端點只認 light、dark：不接受 id、路徑或其他設定鍵，也不能拿來讀別的附件。</summary>
    [Fact]
    public async Task PublicEndpoint_OnlyTheTwoVariants()
    {
        (await Upload(_app.AsUser(), "light", LogoBytes.Png())).EnsureSuccessStatusCode();
        var id = Setting("brand.logoLight")!;
        var anonymous = _app.AsUser(null);
        foreach (var query in new[] { "", "?variant=", "?variant=LIGHT", $"?variant={id}", "?variant=../light", "?variant=logoLight", "?variant=site.name", $"?id={id}", "?variant=light&variant=dark" })
            (await anonymous.GetAsync(PublicLogo + query)).StatusCode.Should().Be(HttpStatusCode.NotFound, query);
        (await anonymous.GetAsync($"{PublicLogo}/{id}")).StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await anonymous.PostAsync($"{PublicLogo}?variant=light", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>設定值被改成別的附件（例如直接改資料庫）：內容不是影像就不回，不會變成任意檔案的公開下載點。</summary>
    [Fact]
    public async Task PublicEndpoint_StoredFileNotAnImage_404()
    {
        (await Upload(_app.AsUser(), "light", LogoBytes.Png())).EnsureSuccessStatusCode();
        File.WriteAllText(DiskFiles().Single(), "<script>alert(1)</script>");
        (await _app.AsUser(null).GetAsync($"{PublicLogo}?variant=light")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Upload_UnknownVariant_400_NothingStored()
    {
        (await Upload(_app.AsUser(), "print", LogoBytes.Png())).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Remove(_app.AsUser(), "print")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        DiskFiles().Should().BeEmpty();
    }

    // ---- 主色與外觀回應 ----

    [Fact]
    public async Task Theme_NothingConfigured_HasNoBrand()
    {
        (await Theme(_app.AsUser(null))).TryGetProperty("brand", out _).Should().BeFalse("沒設 Logo 與主色時回應和以前一樣");
        (await JsonOf(await _app.AsUser().GetAsync($"{Base}/me"))).GetProperty("theme").TryGetProperty("brand", out _).Should().BeFalse();
    }

    [Fact]
    public async Task PrimaryColor_SetNormalizedKeptAndCleared()
    {
        var admin = _app.AsUser();
        (await PutTheme(admin, "#0e7c66")).StatusCode.Should().Be(HttpStatusCode.OK);
        var brand = (await Theme(_app.AsUser(null))).GetProperty("brand");
        brand.GetProperty("primaryColor").GetString().Should().Be("#0E7C66");
        brand.GetProperty("hasLogoLight").GetBoolean().Should().BeFalse();
        brand.GetProperty("hasLogoDark").GetBoolean().Should().BeFalse();

        (await PutTheme(admin, null)).StatusCode.Should().Be(HttpStatusCode.OK);
        Setting("brand.primaryColor").Should().Be("#0E7C66", "沒帶主色＝不變");
        (await PutTheme(admin, "")).StatusCode.Should().Be(HttpStatusCode.OK);
        Setting("brand.primaryColor").Should().BeNull();
        (await Theme(admin)).TryGetProperty("brand", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("red")]
    [InlineData("#FFF")]
    [InlineData("0E7C66")]
    [InlineData("#0E7C6G")]
    [InlineData("#0E7C66;}")]
    [InlineData("#0E7C66\n")]
    [InlineData("#０E7C66")]
    public async Task PrimaryColor_Invalid_400_NothingSaved(string color)
    {
        var res = await PutTheme(_app.AsUser(), color, "示範科技");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(res)).GetProperty("errors").GetProperty("primaryColor")[0].GetString().Should().Be("主色要是 #RRGGBB 格式");
        Setting("brand.primaryColor").Should().BeNull();
        Setting("site.name").Should().BeNull();
    }

    /// <summary>資料庫裡的壞值不回給前端（前端會把它寫進樣式）。</summary>
    [Fact]
    public async Task PrimaryColor_BadStoredValue_IsIgnored()
    {
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<SystemSetting>().Add(new SystemSetting { Key = "brand.primaryColor", Value = "red;}body{display:none" });
            db.SaveChanges();
        }
        (await Theme(_app.AsUser(null))).TryGetProperty("brand", out _).Should().BeFalse();
    }

    /// <summary>公司名稱平常不回給未登入的人（au1a 審查）；放了 Logo 之後登入頁要一起顯示，才回。</summary>
    [Fact]
    public async Task SiteName_AnonymousOnlyWhenLightLogoIsSet()
    {
        var admin = _app.AsUser();
        (await PutTheme(admin, "#0E7C66", "示範科技")).EnsureSuccessStatusCode();
        (await Theme(_app.AsUser(null))).TryGetProperty("siteName", out _).Should().BeFalse();
        (await Upload(admin, "dark", LogoBytes.Png())).EnsureSuccessStatusCode();
        (await Theme(_app.AsUser(null))).TryGetProperty("siteName", out _).Should().BeFalse("只有深色版不顯示 Logo");
        (await Upload(admin, "light", LogoBytes.Png())).EnsureSuccessStatusCode();
        (await Theme(_app.AsUser(null))).GetProperty("siteName").GetString().Should().Be("示範科技");

        var me = (await JsonOf(await _app.AsUser("sales01").GetAsync($"{Base}/me"))).GetProperty("theme");
        me.GetProperty("siteName").GetString().Should().Be("示範科技");
        me.GetProperty("brand").GetProperty("hasLogoLight").GetBoolean().Should().BeTrue();
        me.GetProperty("brand").GetProperty("primaryColor").GetString().Should().Be("#0E7C66");
    }

    [Fact]
    public async Task Version_ChangesWithLogo_AndRemoveClears()
    {
        var admin = _app.AsUser();
        var first = (await JsonOf(await Upload(admin, "light", LogoBytes.Png()))).GetProperty("brand").GetProperty("version").GetString();
        var second = (await JsonOf(await Upload(admin, "light", LogoBytes.Jpeg()))).GetProperty("brand").GetProperty("version").GetString();
        second.Should().NotBeNullOrEmpty().And.NotBe(first);
        second.Should().NotContain(Setting("brand.logoLight")!);

        (await Remove(admin, "light")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _app.AsUser(null).GetAsync($"{PublicLogo}?variant=light")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Theme(admin)).TryGetProperty("brand", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Me_Limits_CarryLogoLimits()
    {
        var limits = (await JsonOf(await _app.AsUser().GetAsync($"{Base}/me"))).GetProperty("limits");
        limits.GetProperty("brandLogoBytes").GetInt32().Should().Be(512 * 1024);
        limits.GetProperty("brandLogoEdge").GetInt32().Should().Be(2000);
    }

    /// <summary>#581：只設了一張 Logo 的站跑初始化指令，不補另一張示範 Logo（兩種主題會變成不同公司的圖）；其餘沒設的照常填。</summary>
    [Theory]
    [InlineData("light", "brand.logoDark")]
    [InlineData("dark", "brand.logoLight")]
    public async Task DemoIdentity_OneLogoSet_DoesNotAddTheOther(string variant, string otherKey)
    {
        (await Upload(_app.AsUser(), variant, LogoBytes.Png())).EnsureSuccessStatusCode();
        using (var scope = _app.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            (await DynamicModules.Application.Dynamic.DemoService.DemoBrand.SetIdentityAsync(
                sp.GetRequiredService<DynamicModules.Application.Dynamic.BrandService.BrandLogoWriter>(),
                sp.GetRequiredService<DynamicModules.Domain.Repositories.Dynamic.ISystemSettingRepository>(),
                sp.GetRequiredService<DynamicModules.Domain.Repositories.Dynamic.IUnitOfWork>(), default)).Should().BeNull();
        }
        Setting(otherKey).Should().BeNull();
        Setting("brand.primaryColor").Should().Be("#0E7C66");
        DiskFiles().Should().ContainSingle();
    }

    // ---- R-05：Logo 不是孤兒 ----

    [Fact]
    public async Task R05_Sweep_KeepsBothLogos_AndRemovesReplacedOnes()
    {
        var admin = _app.AsUser();
        (await Upload(admin, "light", LogoBytes.Png(10, 10))).EnsureSuccessStatusCode();
        (await Upload(admin, "light", LogoBytes.Png(20, 20))).EnsureSuccessStatusCode();
        (await Upload(admin, "dark", LogoBytes.Png(30, 30))).EnsureSuccessStatusCode();
        DiskFiles().Should().HaveCount(3);

        var swept = await JsonOf(await admin.PostAsync($"{Base}/attachments/sweep?graceMinutes=0", null));
        swept.GetProperty("deleted").GetInt32().Should().Be(1, "只有被換掉的那張是孤兒");
        foreach (var variant in new[] { "light", "dark" })
            (await _app.AsUser(null).GetAsync($"{PublicLogo}?variant={variant}")).StatusCode.Should().Be(HttpStatusCode.OK, variant);
    }

    // ---- 稽核 ----

    [Fact]
    public async Task Writes_AreAudited_WithoutFileIds()
    {
        var admin = _app.AsUser();
        (await Upload(admin, "light", LogoBytes.Png())).EnsureSuccessStatusCode();
        var id = Setting("brand.logoLight")!;
        (await PutTheme(admin, "#0E7C66")).EnsureSuccessStatusCode();
        (await Remove(admin, "light")).EnsureSuccessStatusCode();

        using var scope = _app.Services.CreateScope();
        var rows = scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AuditLogEntry>().AsNoTracking()
            .Where(a => a.Action == "theme.update").OrderBy(a => a.Id).ToList();
        rows.Should().HaveCount(3);
        rows.Should().OnlyContain(r => r.ActorUserId == "admin" && r.SummaryJson != null && !r.SummaryJson.Contains(id));
        rows[0].SummaryJson.Should().Contain("logoLight");
        rows[1].SummaryJson.Should().Contain("#0E7C66");
    }
}
