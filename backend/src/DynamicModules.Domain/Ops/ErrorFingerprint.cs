using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DynamicModules.Domain.Ops;

/// <summary>錯誤指紋與訊息正規化（純函式）：同一個缺陷在不同資料、不同行號下得到同一個指紋。</summary>
public static partial class ErrorFingerprint
{
    // 以下常數皆為技術限制（設計 §12）
    public const int Version = 1;
    public const int Length = 16;
    public const int MessageMax = 200;
    public const int FrameCount = 3;
    public const string ProductPrefix = "DynamicModules.";

    public static string NormalizeMessage(string? message)
    {
        if (string.IsNullOrEmpty(message)) return "";
        var s = QuotedRegex().Replace(message, "{s}");
        s = EmailRegex().Replace(s, "{email}");
        s = GuidRegex().Replace(s, "{guid}");
        s = HexRegex().Replace(s, "{hex}");
        s = NumberRegex().Replace(s, "{n}");
        return s.Length > MessageMax ? s[..MessageMax] : s;
    }

    public static string NormalizeFrame(string declaringTypeFullName, string methodName)
    {
        var type = ArityRegex().Replace(declaringTypeFullName, "");
        var method = ArityRegex().Replace(methodName, "");
        var plus = type.IndexOf("+<", StringComparison.Ordinal);
        if (plus >= 0)
        {
            var inner = type[(plus + 2)..];
            type = type[..plus];
            // 非同步狀態機：+<Handle>d__5 的 MoveNext 即 Handle
            if (method == "MoveNext")
            {
                var end = inner.IndexOf('>');
                if (end > 0) method = inner[..end];
            }
        }
        var m = GroupRegex().Match(method);
        if (m.Success) method = m.Groups[1].Value;
        return $"{type}.{method}";
    }

    public static IReadOnlyList<string> ClientFrames(string? stack)
    {
        var result = new List<string>();
        foreach (var (fn, url) in StackEntries(stack))
        {
            var file = url.Split('?')[0];
            file = file[(file.LastIndexOf('/') + 1)..];
            file = ViteHashRegex().Replace(file, "");
            result.Add($"{(string.IsNullOrEmpty(fn) ? "?" : fn)}@{file}");
            if (result.Count == FrameCount) break;
        }
        return result;
    }

    /// <summary>前端呼叫框的函式名稱固定寫這個：函式名稱由呼叫端提供、無法驗證，不送（審查 M1 r2）。</summary>
    public const string ClientFunctionPlaceholder = "?";

    /// <summary>
    /// 事件存的前端呼叫框（O3 §12.3，會進匿名回報；審查 M1）：只收同一個站台（<paramref name="host"/>）、路徑恰好是 <c>/assets/&lt;檔名&gt;</c>、
    /// 檔名在產品建置實際產出的資產清單（<paramref name="assets"/>）裡的框；帶查詢字串或片段、多一層目錄、清單外的檔名一律不收。
    /// 存成「<c>?@</c>去掉 Vite 雜湊的檔名」：函式名稱不收。清單是空的（開發模式、讀不到建置產物）時回空陣列。指紋仍用 <see cref="ClientFrames"/>。
    /// </summary>
    public static IReadOnlyList<string> ProductClientFrames(string? stack, string? host, IReadOnlySet<string> assets)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(host) || assets.Count == 0) return result;
        foreach (var (_, url) in StackEntries(stack))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                || !string.Equals(uri.Authority, host, StringComparison.OrdinalIgnoreCase)
                || uri.Query.Length > 0 || uri.Fragment.Length > 0) continue;
            var path = uri.AbsolutePath;
            if (!path.StartsWith(AssetsPath, StringComparison.Ordinal)) continue;
            var asset = path[AssetsPath.Length..];
            if (asset.Contains('/') || !assets.Contains(asset)) continue;
            var file = ViteHashRegex().Replace(asset, "");
            if (!AssetFileRegex().IsMatch(file)) continue;
            result.Add($"{ClientFunctionPlaceholder}@{file}");
            if (result.Count == FrameCount) break;
        }
        return result;
    }

    private const string AssetsPath = "/assets/";

    private static IEnumerable<(string? Fn, string Url)> StackEntries(string? stack)
    {
        if (string.IsNullOrEmpty(stack)) yield break;
        foreach (var raw in stack.Split('\n'))
        {
            var line = raw.Trim();
            var chrome = ChromeRegex().Match(line);
            if (chrome.Success)
            {
                yield return (chrome.Groups[1].Success ? chrome.Groups[1].Value : null, chrome.Groups[2].Value);
                continue;
            }
            var ff = FirefoxRegex().Match(line);
            if (ff.Success) yield return (ff.Groups[1].Value, ff.Groups[2].Value);
        }
    }

    public static string ForServer(string exceptionType, string? message, IEnumerable<string> frames, string? routeTemplate) =>
        Hash(["server", exceptionType, NormalizeMessage(message), string.Join("|", ProductFrames(frames)), routeTemplate ?? ""]);

    /// <summary>伺服器指紋用的產品框：<see cref="ProductPrefix"/> 開頭的前 <see cref="FrameCount"/> 個（事件的 <c>Frames</c> 欄也存這幾個，O3 §12.3）。</summary>
    public static IReadOnlyList<string> ProductFrames(IEnumerable<string> frames) =>
        frames.Where(f => f.StartsWith(ProductPrefix, StringComparison.Ordinal)).Take(FrameCount).ToList();

    public static string ForClient(string kind, string? name, string? message, IReadOnlyList<string> frames, string? routeTemplate) =>
        Hash(["client", kind, name ?? "", NormalizeMessage(message),
            string.Join("|", frames.Take(FrameCount)), routeTemplate ?? ""]);

    /// <summary>基礎設施類（健康檢查、通道）與安全類事件的指紋：種類＋代碼（維運設計 §17.2.2）。</summary>
    public static string ForInfra(string kind, string code) => Hash([kind, code]);

    /// <summary>客戶設定類事件的指紋：ruleKind、moduleKey、ruleId、錯誤碼（維運設計 §17.2.2）。</summary>
    public static string ForConfig(string ruleKind, string? moduleKey, long? ruleId, string errorCode) =>
        Hash(["config", ruleKind, moduleKey ?? "", ruleId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", errorCode]);

    private static string Hash(string[] parts)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts)));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..Length];
    }

    [GeneratedRegex(@"'[^']*'|""[^""]*""")] private static partial Regex QuotedRegex();
    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")] private static partial Regex EmailRegex();
    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")] private static partial Regex GuidRegex();
    [GeneratedRegex(@"\b(?=[0-9a-fA-F]*[a-fA-F])[0-9a-fA-F]{8,}\b")] private static partial Regex HexRegex();
    [GeneratedRegex(@"\d+")] private static partial Regex NumberRegex();
    [GeneratedRegex(@"`\d+")] private static partial Regex ArityRegex();
    [GeneratedRegex(@"^<([^>]+)>")] private static partial Regex GroupRegex();
    [GeneratedRegex(@"^at (?:(.+?) \()?(.+?):\d+:\d+\)?$")] private static partial Regex ChromeRegex();
    [GeneratedRegex(@"^[A-Za-z0-9_-][A-Za-z0-9_.-]{0,99}\.m?js\z")] private static partial Regex AssetFileRegex();
    [GeneratedRegex(@"^([^@\s]*)@(.+?):\d+:\d+$")] private static partial Regex FirefoxRegex();
    [GeneratedRegex(@"-[A-Za-z0-9_-]{8}(?=\.js$)")] private static partial Regex ViteHashRegex();
}
