namespace DynamicModules.Application.Common;

/// <summary>
/// 這次寫入使用者已確認的警告鍵（s2g4 C-07，設計 §15.3 D-44）：WebAPI 由標頭 <c>X-Acknowledge</c>（逗號分隔）填入，MCP 寫入工具由 acknowledge 參數填入。
/// 警告類的檢查與佔用守衛只在回應列出的鍵全部被確認時放行；沒有確認一律擋（fail closed）。
/// </summary>
public sealed class WriteAcknowledgement
{
    public const string Header = "X-Acknowledge";
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

    public IReadOnlySet<string> Keys => _keys;

    public void Add(IEnumerable<string?>? keys)
    {
        foreach (var k in keys ?? [])
            if (!string.IsNullOrWhiteSpace(k)) _keys.Add(k.Trim());
    }

    /// <summary>不沿用請求帶來的確認（還原後自動接回參照時）。</summary>
    public void Clear() => _keys.Clear();

    public void AddHeader(string? header) => Add(header?.Split(','));
}

/// <summary>一則要使用者確認的警告：Key 是檢查代號或 <c>allocation:&lt;佔用模組&gt;</c>。</summary>
public sealed record WriteWarning(string Key, string Message);

public static class WriteWarnings
{
    public const string AllocationPrefix = "allocation:";

    /// <summary>
    /// 沒被確認的警告 → 409：message 是全部警告的文字，params.warnings 是要確認的鍵（逗號分隔；畫面與 MCP 都從這裡取，重送時原樣帶回）。全部確認時 null。
    /// </summary>
    public static ServiceResult? Unacknowledged(IReadOnlyList<WriteWarning> warnings, WriteAcknowledgement ack, MessageRef message, string code) =>
        warnings.Count == 0 || warnings.All(w => ack.Keys.Contains(w.Key))
            ? null
            : ServiceResult.Conflict(message, code, new { warnings = string.Join(",", warnings.Select(w => w.Key).Distinct()) });
}
