using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace DynamicModules.Domain.Text;

/// <summary>
/// 文字欄位的格式樣式（s3c 設計 §10 K-10）：.NET Regex，整個值都要符合（等同前後加 ^…$）。
/// 防 ReDoS 的技術限制（可寫死清單 §21）：<see cref="RegexOptions.NonBacktracking"/>（線性時間，不支援回溯參照與環視）、比對逾時、樣式長度上限。
/// </summary>
public static class TextPattern
{
    /// <summary>樣式長度上限（技術限制）。</summary>
    public const int MaxLength = 200;

    /// <summary>單次比對逾時（技術限制）；逾時當成不符合。</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);

    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    /// <summary>快取的樣式數上限（技術限制）：超過就整個清掉重建，樣式來自欄位設定，數量本來就少。</summary>
    private const int MaxCached = 1000;

    private static readonly ConcurrentDictionary<string, Regex?> Cache = new(StringComparer.Ordinal);

    /// <summary>樣式能用：非空白、不超過上限、NonBacktracking 編譯得過。</summary>
    public static bool IsValid(string? pattern) => Compile(pattern) is not null;

    /// <summary>值是否符合樣式；樣式不能用或比對逾時回 false（fail closed）。</summary>
    public static bool IsMatch(string pattern, string value)
    {
        if (Compile(pattern) is not { } regex) return false;
        try
        {
            return regex.IsMatch(value);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static Regex? Compile(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > MaxLength) return null;
        if (Cache.Count > MaxCached) Cache.Clear();
        return Cache.GetOrAdd(pattern, static p =>
        {
            try
            {
                // 先單獨編譯：不平衡的括號（如 a)|(b）包進 ^(?:…)$ 會變成合法但不再整段比對的樣式
                _ = new Regex(p, Options, Timeout);
                return new Regex($"^(?:{p})$", Options, Timeout);
            }
            catch (ArgumentException)
            {
                return null;   // 語法錯誤
            }
            catch (NotSupportedException)
            {
                return null;   // NonBacktracking 不支援的構造（回溯參照、環視、原子群組）
            }
        });
    }
}
