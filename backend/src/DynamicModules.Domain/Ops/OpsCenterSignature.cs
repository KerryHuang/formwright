using System.Security.Cryptography;
using System.Text;

namespace DynamicModules.Domain.Ops;

/// <summary>
/// 對維運中心請求的 HMAC 簽章（O3 設計 §5.3、O3-T4）：
/// canonical＝<c>fw1\n{keyId}\n{timestamp}\n{method}\n{path}\n{hex(SHA-256(body UTF-8))}</c>，
/// signature＝<c>fw1=</c>＋base64url(HMAC-SHA256(key, canonical))。維運中心（TypeScript）與發版腳本（Node）算法相同，
/// 共用測試向量在 <c>shared/ops-center/hmac-cases.json</c>。o3c 的事件推送用它簽章。
/// </summary>
public static class OpsCenterSignature
{
    public const string Prefix = "fw1=";

    public static string BodySha256(string body) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

    public static string Canonical(string keyId, long timestamp, string method, string path, string body) =>
        $"fw1\n{keyId}\n{timestamp}\n{method}\n{path}\n{BodySha256(body)}";

    public static string Sign(byte[] key, string canonical) =>
        Prefix + Base64Url(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(canonical)));

    /// <summary>金鑰是 base64url（無補齊）；格式不對丟 <see cref="FormatException"/>。</summary>
    public static byte[] KeyFromBase64Url(string key)
    {
        var s = key.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
