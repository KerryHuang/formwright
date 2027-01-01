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

    /// <summary>收集中的警告；沒有在收集時 null。</summary>
    internal WarningCollector? Collector { get; private set; }

    /// <summary>
    /// 開始收集（匯入逐列寫入時，匯入設計 §5.8）：期間內層請求的警告先記下、不中止，由呼叫端跑完全部再用
    /// <see cref="WarningCollector.Unacknowledged"/> 一次問；沒有全部確認就要整批回滾。
    /// </summary>
    public WarningCollector Collect() => Collector = new WarningCollector(this, () => Collector = null);
}

/// <summary>一則要使用者確認的警告：Key 是檢查代號或 <c>allocation:&lt;佔用模組&gt;</c>。</summary>
public sealed record WriteWarning(string Key, string Message);

/// <summary>收集到的一列：給畫面逐列列出。</summary>
public sealed record WarningRow(int Line, string Message);

public sealed class WarningCollector(WriteAcknowledgement ack, Action stop) : IDisposable
{
    private readonly List<(int Line, WriteWarning Warning, string Code)> _items = [];

    /// <summary>正在處理的檔案行號。</summary>
    public int Line { get; set; }

    internal void Add(IEnumerable<WriteWarning> warnings, string code) => _items.AddRange(warnings.Select(w => (Line, w, code)));

    /// <summary>
    /// 有沒確認的警告 → 409，列出全部命中的列（含已確認的鍵：確認過的那次看到的列可能不同）；<c>params.warnings</c> 維持去重的鍵、逗號分隔。全部確認時 null。
    /// </summary>
    public ServiceResult? Unacknowledged()
    {
        if (_items.All(i => ack.Keys.Contains(i.Warning.Key))) return null;
        var allocationOnly = _items.All(i => i.Code == MessageText.AllocationGuardWarning);
        var texts = _items.Select(i => i.Warning.Message).Distinct();
        return ServiceResult.Conflict(
            allocationOnly ? MessageRef.Literal(string.Join(" ", texts)) : MessageRef.Of(MessageText.CheckWarning, MessageRef.Literal(string.Join("；", texts))),
            allocationOnly ? MessageText.AllocationGuardWarning : MessageText.CheckWarning,
            new
            {
                warnings = string.Join(",", _items.Select(i => i.Warning.Key).Distinct()),
                warningRows = _items.DistinctBy(i => (i.Line, i.Warning.Key, i.Warning.Message)).Select(i => new WarningRow(i.Line, i.Warning.Message)).ToList()
            });
    }

    public void Dispose() => stop();
}

public static class WriteWarnings
{
    public const string AllocationPrefix = "allocation:";

    /// <summary>
    /// 沒被確認的警告 → 409：message 是全部警告的文字，params.warnings 是要確認的鍵（逗號分隔；畫面與 MCP 都從這裡取，重送時原樣帶回）。全部確認時 null。
    /// </summary>
    public static ServiceResult? Unacknowledged(IReadOnlyList<WriteWarning> warnings, WriteAcknowledgement ack, MessageRef message, string code)
    {
        if (ack.Collector is { } collector)
        {
            collector.Add(warnings, code);
            return null;
        }
        return warnings.Count == 0 || warnings.All(w => ack.Keys.Contains(w.Key))
            ? null
            : ServiceResult.Conflict(message, code, new { warnings = string.Join(",", warnings.Select(w => w.Key).Distinct()) });
    }
}
