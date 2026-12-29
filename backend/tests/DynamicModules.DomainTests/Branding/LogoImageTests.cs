using System.Text;
using DynamicModules.Domain.Branding;
using DynamicModules.TestSupport;
using FluentAssertions;

namespace DynamicModules.DomainTests.Branding;

/// <summary>客戶 Logo 的檔案判定（階段 5 設計 §11.1、T-V40a）：只看內容，不看副檔名；只讀標頭與區段，不解碼像素。</summary>
public class LogoImageTests
{
    [Fact]
    public void Formats_AreRecognizedByContent_WithDimensions()
    {
        LogoImage.Inspect(LogoBytes.Png(300, 80)).Should().Be(new LogoImageInfo(LogoFormat.Png, 300, 80));
        LogoImage.Inspect(LogoBytes.Jpeg(1999, 700)).Should().Be(new LogoImageInfo(LogoFormat.Jpeg, 1999, 700), "尺寸取正式的 SOF，不取 APP1 縮圖裡的");
        LogoImage.Inspect(LogoBytes.WebpLossy(640, 200)).Should().Be(new LogoImageInfo(LogoFormat.Webp, 640, 200));
        LogoImage.Inspect(LogoBytes.WebpLossless(1201, 333)).Should().Be(new LogoImageInfo(LogoFormat.Webp, 1201, 333));
        LogoImage.Inspect(LogoBytes.WebpExtended(100, 50, 100, 50)).Should().Be(new LogoImageInfo(LogoFormat.Webp, 100, 50));
        LogoImage.Inspect(LogoBytes.WebpAnimated(120, 60, 120, 60)).Should().Be(new LogoImageInfo(LogoFormat.Webp, 120, 60));
    }

    [Fact]
    public void ContentType_FollowsFormat()
    {
        LogoImage.ContentTypeOf(LogoFormat.Png).Should().Be("image/png");
        LogoImage.ContentTypeOf(LogoFormat.Jpeg).Should().Be("image/jpeg");
        LogoImage.ContentTypeOf(LogoFormat.Webp).Should().Be("image/webp");
    }

    /// <summary>畫布寫小、裡面的影像很大：取較大的，像素上限不能靠謊報繞過。</summary>
    [Fact]
    public void Webp_UnderstatedCanvas_UsesLargestImage()
    {
        LogoImage.Inspect(LogoBytes.WebpExtended(10, 10, 9000, 20))!.LongEdge.Should().Be(9000);
        LogoImage.Inspect(LogoBytes.WebpAnimated(10, 10, 20, 9000))!.LongEdge.Should().Be(9000, "影格裡面的影像也算");
    }

    /// <summary>漸進式 JPEG 有好幾段影像資料，資料裡的 FF00、RST 不是區段；結尾之後的多餘位元組不影響。</summary>
    [Fact]
    public void Jpeg_MultipleScans_RestartMarkers_TrailingBytes_AreAccepted()
    {
        var jpeg = LogoBytes.Jpeg(300, 80);
        byte[] secondScan = [0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x11, 0xFF, 0x00, 0x22, 0xFF, 0xD0, 0x33];
        LogoImage.Inspect([.. jpeg[..^2], .. secondScan, 0xFF, 0xD9, 0x00, 0x00]).Should().Be(new LogoImageInfo(LogoFormat.Jpeg, 300, 80));
    }

    public static TheoryData<string, byte[]> Rejected() => new()
    {
        { "空檔", [] },
        { "SVG", LogoBytes.Svg() },
        { "SVG 前面有 XML 宣告", Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><svg/>") },
        { "HTML", "<!doctype html><script>alert(1)</script>"u8.ToArray() },
        { "GIF", "GIF89a\x0a\x00\x0a\x00\x00\x00\x00"u8.ToArray() },
        { "只有 PNG 簽章", LogoBytes.Png()[..8] },
        { "PNG 簽章後面接 SVG", [.. LogoBytes.Png()[..8], .. LogoBytes.Svg()] },
        { "PNG 缺結尾區段", LogoBytes.Png()[..^12] },
        { "PNG 區段長度超出檔案", BadLength() },
        { "PNG 寬 0", LogoBytes.Png(0, 10) },
        { "PNG 寬為負（最高位元為 1）", LogoBytes.Png(-5, 10) },
        { "JPEG 只有開頭", [0xFF, 0xD8, 0xFF] },
        { "JPEG 沒有尺寸", [0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x02, 0xFF, 0xD9] },
        { "JPEG 高 0", LogoBytes.Jpeg(10, 0) },
        { "JPEG 掃描標頭後沒有影像資料與結尾", LogoBytes.Jpeg()[..^4] },
        { "JPEG 掃描標頭後直接結尾", [.. LogoBytes.Jpeg()[..^4], 0xFF, 0xD9] },
        { "JPEG 有影像資料但沒有結尾", LogoBytes.Jpeg()[..^2] },
        { "PNG 影像區段是空的", LogoBytes.Png(padding: 0) },
        { "RIFF 但不是 WebP", [.. "RIFF"u8, 4, 0, 0, 0, .. "WAVE"u8] },
        { "WebP 只有畫布沒有影像", LogoBytes.WebpCanvasOnly() },
        { "WebP 截斷", LogoBytes.WebpLossy()[..^6] },
        { "WebP 只有 VP8 標頭", LogoBytes.WebpHeaderOnly() },
        { "WebP 只有 VP8L 標頭", LogoBytes.WebpLosslessHeaderOnly() },
        { "WebP 影格裡沒有影像", LogoBytes.WebpAnimated(10, 10, 10, 10, image: false) },
        { "WebP 檔案比 RIFF 宣告的短（截在區段邊界）", Shortened() },
    };

    private static byte[] Shortened()
    {
        var webp = LogoBytes.WebpLossy();
        webp[4] += 20;   // RIFF 宣告的長度比實際多一個區段
        return webp;
    }

    private static byte[] BadLength()
    {
        var png = LogoBytes.Png();
        png[33] = 0x7F;   // 第二個區段（IDAT）長度的最高位元組
        return png;
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    public void NotAnAcceptedImage_ReturnsNull(string why, byte[] bytes) => LogoImage.Inspect(bytes).Should().BeNull(why);

    /// <summary>截在任何一個位元組都拒絕，也不丟例外（公開檔案內容不可信）。</summary>
    [Fact]
    public void AnyTruncation_IsRejected()
    {
        foreach (var file in new[] { LogoBytes.Png(), LogoBytes.Jpeg(), LogoBytes.WebpLossy(), LogoBytes.WebpLossless(), LogoBytes.WebpExtended(10, 10, 10, 10), LogoBytes.WebpAnimated(10, 10, 10, 10) })
        {
            LogoImage.Inspect(file).Should().NotBeNull();
            for (var n = 0; n < file.Length; n++) LogoImage.Inspect(file.AsSpan(0, n)).Should().BeNull($"{n}/{file.Length}");
        }
    }
}
