using System.Buffers.Binary;
using System.Text;

namespace DynamicModules.TestSupport;

/// <summary>測試用的 Logo 檔（客戶 Logo，階段 5 設計 §11）：只組出標頭與區段結構，像素資料是填充的假資料——後端只讀結構、不解碼。</summary>
internal static class LogoBytes
{
    public static byte[] Png(int width = 40, int height = 20, int padding = 16)
    {
        using var s = new MemoryStream();
        s.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        PngChunk(s, "IHDR", ihdr);
        PngChunk(s, "IDAT", new byte[padding]);
        PngChunk(s, "IEND", []);
        return s.ToArray();
    }

    public static void PngChunk(Stream s, string type, byte[] data)
    {
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(n, data.Length);
        s.Write(n);
        s.Write(Encoding.ASCII.GetBytes(type));
        s.Write(data);
        s.Write(new byte[4]);   // CRC：後端不驗，瀏覽器解不開就退回表匠標誌
    }

    /// <summary>APP1 裡夾一張縮圖的尺寸標頭（假的 SOF），正式尺寸在後面的 SOF。</summary>
    public static byte[] Jpeg(int width = 40, int height = 20)
    {
        using var s = new MemoryStream();
        s.Write([0xFF, 0xD8]);
        s.Write([0xFF, 0xE1, 0x00, 0x0C, 0xFF, 0xC0, 0x00, 0x08, 0x08, 0x00, 0x01, 0x00, 0x01, 0x01]);
        s.Write([0xFF, 0xC2, 0x00, 0x0B, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 0x01, 0x01, 0x11, 0x00]);
        s.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x12, 0x34]);
        s.Write([0xFF, 0xD9]);
        return s.ToArray();
    }

    private static byte[] Riff(params (string Type, byte[] Data)[] chunks)
    {
        using var body = new MemoryStream();
        Span<byte> n = stackalloc byte[4];
        foreach (var (type, data) in chunks)
        {
            body.Write(Encoding.ASCII.GetBytes(type));
            BinaryPrimitives.WriteInt32LittleEndian(n, data.Length);
            body.Write(n);
            body.Write(data);
            if (data.Length % 2 == 1) body.WriteByte(0);
        }
        using var s = new MemoryStream();
        s.Write("RIFF"u8);
        BinaryPrimitives.WriteInt32LittleEndian(n, (int)body.Length + 4);
        s.Write(n);
        s.Write("WEBP"u8);
        s.Write(body.ToArray());
        return s.ToArray();
    }

    /// <summary>關鍵影格、第一分割區 2 個位元組（標頭後面那兩個）。</summary>
    private static byte[] Vp8Data(int width, int height) =>
        [0x50, 0, 0, 0x9D, 0x01, 0x2A, (byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8), 0, 0];

    private static byte[] U24(int v) => [(byte)v, (byte)(v >> 8), (byte)(v >> 16)];

    public static byte[] WebpLossy(int width = 40, int height = 20) => Riff(("VP8 ", Vp8Data(width, height)));

    public static byte[] WebpLossless(int width = 40, int height = 20)
    {
        var bits = (uint)(width - 1) | ((uint)(height - 1) << 14);
        var data = new byte[8];
        data[0] = 0x2F;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(1), bits);
        return Riff(("VP8L", data));
    }

    /// <summary>延伸格式：畫布尺寸與裡面影像的尺寸可以分開給（謊報畫布的檔）。</summary>
    public static byte[] WebpExtended(int canvasWidth, int canvasHeight, int imageWidth, int imageHeight) =>
        Riff(("VP8X", [0, 0, 0, 0, .. U24(canvasWidth - 1), .. U24(canvasHeight - 1)]), ("VP8 ", Vp8Data(imageWidth, imageHeight)));

    /// <summary>動畫格式的一個影格：影格宣告的尺寸與裡面影像的尺寸分開給；<paramref name="image"/> 為 false 時影格裡沒有影像。</summary>
    public static byte[] WebpAnimated(int frameWidth, int frameHeight, int imageWidth, int imageHeight, bool image = true)
    {
        byte[] vp8 = image ? WebpLossy(imageWidth, imageHeight)[12..] : [];
        return Riff(("VP8X", [2, 0, 0, 0, .. U24(frameWidth - 1), .. U24(frameHeight - 1)]), ("ANIM", new byte[6]),
            ("ANMF", [.. new byte[6], .. U24(frameWidth - 1), .. U24(frameHeight - 1), .. new byte[4], .. vp8]));
    }

    /// <summary>VP8 區段只有尺寸標頭，後面沒有影像資料。</summary>
    public static byte[] WebpHeaderOnly() => Riff(("VP8 ", Vp8Data(40, 20)[..10]));

    public static byte[] WebpLosslessHeaderOnly() => Riff(("VP8L", [0x2F, 39, 0, 0, 0]));

    public static byte[] WebpCanvasOnly() => Riff(("VP8X", [0, 0, 0, 0, .. U24(9), .. U24(9)]));

    public static byte[] Svg() => Encoding.UTF8.GetBytes(
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\"><script>alert(1)</script></svg>");
}
