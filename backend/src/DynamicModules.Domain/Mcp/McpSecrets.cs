using System.Security.Cryptography;
using System.Text;

namespace DynamicModules.Domain.Mcp;

/// <summary>
/// 權杖與確認碼的產生與雜湊（設計 §5.1、§6.3；寫死清單：安全）。明文只回給使用者一次，資料表只存 SHA-256 小寫十六進位；
/// 資料庫以雜湊等值查到列之後，應用層再以 <see cref="HashEquals"/>（<see cref="CryptographicOperations.FixedTimeEquals"/>）比對才算命中。
/// mcp4a 多三種 OAuth 祕密（mcp4 設計 T-02）：access token <c>fwa_</c>、refresh token <c>fwr_</c>、授權碼 <c>fwo_</c>，形狀與熵同個人權杖。
/// </summary>
public static class McpSecrets
{
    public const string TokenPrefix = "fwp_", ConfirmationPrefix = "fwc_";
    public const string AccessPrefix = "fwa_", RefreshPrefix = "fwr_", CodePrefix = "fwo_";

    /// <summary>不能出現在網址參數、稽核、log 的明文前綴（閘門的 query 檢查與稽核摘要遮罩共用）。</summary>
    public static IReadOnlyList<string> SecretPrefixes { get; } = [TokenPrefix, ConfirmationPrefix, AccessPrefix, RefreshPrefix, CodePrefix];

    private const string Base62 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    // 隨機部分的字數：43 個 base62 字元 ≥ 256 位元（32 bytes），22 個 ≥ 128 位元（16 bytes）
    private const int TokenChars = 43, ConfirmationChars = 22;

    /// <summary>權杖全長（前綴＋隨機部分）；OAuth 三種祕密同長。</summary>
    public const int TokenLength = 4 + TokenChars;

    /// <summary><c>fwp_</c>＋43 個 base62 字元（逐字以 <see cref="RandomNumberGenerator"/> 均勻取樣，熵 ≥ 256 位元）。</summary>
    public static string NewToken() => TokenPrefix + RandomNumberGenerator.GetString(Base62, TokenChars);

    /// <summary>OAuth access token（<c>fwa_</c>）。</summary>
    public static string NewAccessToken() => AccessPrefix + RandomNumberGenerator.GetString(Base62, TokenChars);

    /// <summary>OAuth refresh token（<c>fwr_</c>）。</summary>
    public static string NewRefreshToken() => RefreshPrefix + RandomNumberGenerator.GetString(Base62, TokenChars);

    /// <summary>OAuth 授權碼（<c>fwo_</c>）。</summary>
    public static string NewAuthorizationCode() => CodePrefix + RandomNumberGenerator.GetString(Base62, TokenChars);

    /// <summary>
    /// OAuth 授權列的佔位雜湊（mcp4 設計 T-03）：32 bytes 隨機值的雜湊，明文當場丟掉、從不外流，只為了維持 <c>TokenHash</c> 非空唯一。
    /// 形狀與真權杖的雜湊相同，但沒有任何明文能雜湊成它。
    /// </summary>
    public static string NewPlaceholderHash() => Convert.ToHexString(SHA256.HashData(RandomNumberGenerator.GetBytes(32))).ToLowerInvariant();

    /// <summary><c>fwc_</c>＋22 個 base62 字元（熵 ≥ 128 位元）。</summary>
    public static string NewConfirmationCode() => ConfirmationPrefix + RandomNumberGenerator.GetString(Base62, ConfirmationChars);

    /// <summary>形狀檢查（個人權杖 <c>fwp_</c>）：前綴、全長、隨機部分只含 base62。不查資料庫。</summary>
    public static bool LooksLikeToken(string s) => LooksLike(s, TokenPrefix);

    /// <summary>形狀檢查：指定前綴、全長、隨機部分只含 base62。不查資料庫。</summary>
    public static bool LooksLike(string? s, string prefix) =>
        s is not null && s.Length == TokenLength && s.StartsWith(prefix, StringComparison.Ordinal) && s.AsSpan(prefix.Length).IndexOfAnyExcept(Base62) < 0;

    /// <summary>SHA-256 小寫十六進位（64 字）。</summary>
    public static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();

    /// <summary>固定時間比較兩個雜湊字串；長度不同直接回 false。</summary>
    public static bool HashEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));

    /// <summary>末四碼，給使用者辨識權杖。</summary>
    public static string Last4(string token) => token[^4..];
}
