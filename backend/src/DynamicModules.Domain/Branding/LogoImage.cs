using System.Buffers.Binary;

namespace DynamicModules.Domain.Branding;

public enum LogoFormat { Png, Jpeg, Webp }

public sealed record LogoImageInfo(LogoFormat Format, int Width, int Height)
{
    public int LongEdge => Math.Max(Width, Height);
}

/// <summary>
/// 客戶 Logo 的檔案判定（階段 5 設計 §11.1）：只看內容，不信副檔名與 Content-Type；只走標頭與區段結構讀出尺寸，
/// 完全不解碼像素，所以沒有解壓縮炸彈的問題（內容壞掉但結構完整的檔看不出來）。不是完整的 PNG、JPEG、WebP（含 SVG 與偽裝檔）一律回 null。
/// </summary>
public static class LogoImage
{
    // 技術限制（設計 §27）；前端從 GET /me 的 limits 取得，不另寫一份
    public const int MaxBytes = 512 * 1024;
    public const int MaxEdge = 2000;

    public static string ContentTypeOf(LogoFormat format) => format switch
    {
        LogoFormat.Png => "image/png",
        LogoFormat.Jpeg => "image/jpeg",
        LogoFormat.Webp => "image/webp",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    /// <summary>這種格式在附件白名單（政策 A20）裡的副檔名，有任一個在名單內就收。</summary>
    public static IReadOnlyList<string> ExtensionsOf(LogoFormat format) => format switch
    {
        LogoFormat.Png => ["png"],
        LogoFormat.Jpeg => ["jpg", "jpeg"],
        LogoFormat.Webp => ["webp"],
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    public static LogoImageInfo? Inspect(ReadOnlySpan<byte> file)
    {
        var info = Png(file) ?? Jpeg(file) ?? Webp(file);
        return info is { Width: > 0, Height: > 0 } ? info : null;
    }

    /// <summary>簽章、第一個區段是 IHDR、區段長度都在檔案內、有非空的 IDAT，並以 IEND 結束。</summary>
    private static LogoImageInfo? Png(ReadOnlySpan<byte> file)
    {
        if (!file.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return null;
        LogoImageInfo? info = null;
        var hasData = false;
        for (var at = 8; file.Length - at >= 12;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            if (length > file.Length - at - 12) return null;
            var type = file.Slice(at + 4, 4);
            var data = file.Slice(at + 8, (int)length);
            if (info is null)
            {
                if (!type.SequenceEqual("IHDR"u8) || length != 13) return null;
                info = new(LogoFormat.Png, BinaryPrimitives.ReadInt32BigEndian(data), BinaryPrimitives.ReadInt32BigEndian(data[4..]));
            }
            else if (type.SequenceEqual("IDAT"u8)) hasData |= length > 0;
            else if (type.SequenceEqual("IEND"u8)) return hasData ? info : null;
            at += 12 + (int)length;
        }
        return null;
    }

    /// <summary>從 SOI 逐段走到 EOI，SOS 後面要真的有影像資料；尺寸取 SOF，APP 區段裡的縮圖不算。EOI 之後的位元組不看。</summary>
    private static LogoImageInfo? Jpeg(ReadOnlySpan<byte> file)
    {
        if (!file.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8])) return null;
        LogoImageInfo? info = null;
        var hasData = false;
        for (var at = 2; file.Length - at >= 2;)
        {
            if (file[at] != 0xFF) return null;
            var marker = file[at + 1];
            if (marker == 0xFF) { at++; continue; }   // 填充位元組
            if (marker == 0xD9) return hasData ? info : null;
            if (file.Length - at < 4) return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(file[(at + 2)..]);
            if (length < 2 || length > file.Length - at - 2) return null;
            // SOF0～SOF15，扣掉同一段號碼裡的 DHT（C4）、JPG（C8）、DAC（CC）
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (info is not null || length < 8) return null;
                info = new(LogoFormat.Jpeg, BinaryPrimitives.ReadUInt16BigEndian(file[(at + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(file[(at + 5)..]));
            }
            at += 2 + length;
            if (marker != 0xDA) continue;
            // 影像資料走到下一個區段標記為止；FF00 是資料裡的 FF，FFD0～FFD7 是重新同步點。漸進式會有好幾段 SOS
            for (; file.Length - at >= 2 && (file[at] != 0xFF || file[at + 1] is 0x00 or (>= 0xD0 and <= 0xD7)); at += file[at] == 0xFF ? 2 : 1)
                hasData |= file[at] != 0xFF || file[at + 1] == 0;
        }
        return null;
    }

    /// <summary>RIFF 容器裡的 VP8、VP8L 影像與 ANMF 影格；畫布（VP8X）與影像取最大的尺寸，畫布或影格寫小也繞不過上限。</summary>
    private static LogoImageInfo? Webp(ReadOnlySpan<byte> file)
    {
        if (file.Length < 12 || !file.StartsWith("RIFF"u8) || !file[8..].StartsWith("WEBP"u8)) return null;
        // 宣告的長度從 "WEBP" 起算；檔案比宣告的短就是被截斷，多出來的不看
        var size = BinaryPrimitives.ReadUInt32LittleEndian(file[4..]);
        if (size < 4 || size > file.Length - 8) return null;
        int width = 0, height = 0;
        return WebpChunks(file.Slice(12, (int)size - 4), inFrame: false, ref width, ref height) ? new(LogoFormat.Webp, width, height) : null;
    }

    /// <summary>逐段走完，回有沒有影像；影格（ANMF）裡面還是一串區段，同樣要有影像。結構不對回 false。</summary>
    private static bool WebpChunks(ReadOnlySpan<byte> chunks, bool inFrame, ref int width, ref int height)
    {
        var hasImage = false;
        for (var at = 0; chunks.Length - at >= 8;)
        {
            var type = chunks.Slice(at, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(chunks[(at + 4)..]);
            if (length > chunks.Length - at - 8) return false;
            var data = chunks.Slice(at + 8, (int)length);
            (int W, int H)? size = null;
            if (type.SequenceEqual("VP8X"u8))
            {
                if (data.Length < 10) return false;
                size = (U24(data[4..]) + 1, U24(data[7..]) + 1);
            }
            else if (type.SequenceEqual("ANMF"u8))
            {
                if (inFrame || data.Length < 16 || !WebpChunks(data[16..], inFrame: true, ref width, ref height)) return false;
                size = (U24(data[6..]) + 1, U24(data[9..]) + 1);
                hasImage = true;
            }
            else if (type.SequenceEqual("VP8 "u8))
            {
                // 前 3 個位元組：最低位元 0 是關鍵影格，第 5 位元起是第一分割區的長度，那一段要在標頭後面放得下
                if (data.Length <= 10 || (data[0] & 1) != 0 || !data[3..].StartsWith((ReadOnlySpan<byte>)[0x9D, 0x01, 0x2A])) return false;
                if (U24(data) >> 5 is var partition && (partition == 0 || partition > data.Length - 10)) return false;
                size = (BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) & 0x3FFF);
                if (size is { W: 0 } or { H: 0 }) return false;
                hasImage = true;
            }
            else if (type.SequenceEqual("VP8L"u8))
            {
                if (data.Length <= 5 || data[0] != 0x2F) return false;
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[1..]);
                size = ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
                hasImage = true;
            }
            if (size is { } s) (width, height) = (Math.Max(width, s.W), Math.Max(height, s.H));
            // 奇數長度補一個位元組；long 避免接近上限時溢位
            var next = at + 8L + length + (length & 1);
            if (next >= chunks.Length) break;
            at = (int)next;
        }
        return hasImage;
    }

    private static int U24(ReadOnlySpan<byte> b) => b[0] | (b[1] << 8) | (b[2] << 16);
}
