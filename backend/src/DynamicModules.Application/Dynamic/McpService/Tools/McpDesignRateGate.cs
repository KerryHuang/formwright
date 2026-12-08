namespace DynamicModules.Application.Dynamic.McpService.Tools;

/// <summary>
/// AI 設計器寫入的每分鐘上限（mcp3 設計 §7.5、T-06）：每把權杖一個對齊分鐘的固定窗，<c>design.write</c> 的寫入類呼叫放行才計一次；
/// 上限每次由呼叫端從政策 <c>mcp.designWritesPerMinute</c> 讀來傳入。和 <see cref="McpRateGate"/> 的每分鐘上限同時生效（取先到者）。
/// 寫死清單：只在單一實例記憶體（同 MCP 設計 §8.2 已知限制，mcp3 設計 §12 第 6 點）。
/// </summary>
public sealed class McpDesignRateGate(TimeProvider time)
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private readonly object _sync = new();
    private readonly Dictionary<long, (DateTimeOffset Window, int Count)> _windows = new();

    /// <summary>字典裡的權杖數（測試觀察清理用）。</summary>
    public int TrackedTokenCount
    {
        get { lock (_sync) return _windows.Count; }
    }

    /// <summary>放行回 (true, 0) 並計一次；超過上限回 (false, 到下一窗的秒數)。</summary>
    public (bool Allowed, int RetryAfterSeconds) TryTake(long tokenId, int perMinute)
    {
        var now = time.GetUtcNow();
        var window = new DateTimeOffset(now.UtcTicks - now.UtcTicks % Minute.Ticks, TimeSpan.Zero);
        lock (_sync)
        {
            // 過了的窗一律清掉（字典只留本分鐘有寫入的權杖）
            foreach (var stale in _windows.Where(kv => kv.Value.Window != window).Select(kv => kv.Key).ToList()) _windows.Remove(stale);
            var count = _windows.TryGetValue(tokenId, out var current) ? current.Count : 0;
            if (count >= perMinute) return (false, Math.Max(1, (int)Math.Ceiling((window + Minute - now).TotalSeconds)));
            _windows[tokenId] = (window, count + 1);
            return (true, 0);
        }
    }
}
