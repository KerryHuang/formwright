using System.Runtime.CompilerServices;
using DynamicModules.Application.Common;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 預設鏈裡的查表項「已求值但查不到」（tx1a §8.5）：DefaultChainFill 把原因記在這次請求的輸入字典上，
/// RecordValueProcessor 的必填檢查（四條寫入路徑共用的單一接點）取出，把一般的必填錯誤換成這則訊息。
/// 以輸入字典的實例為鍵：字典被複製時（明細列）要呼叫 <see cref="Carry"/>。
/// </summary>
public static class ChainLookupMisses
{
    private static readonly ConditionalWeakTable<object, Dictionary<string, MessageRef>> Notes = new();

    public static void Add(object input, string fieldKey, MessageRef why) => Notes.GetOrCreateValue(input)[fieldKey] = why;

    public static void Clear(object input, string fieldKey)
    {
        if (Notes.TryGetValue(input, out var notes)) notes.Remove(fieldKey);
    }

    public static MessageRef? Get(object input, string fieldKey) =>
        Notes.TryGetValue(input, out var notes) ? notes.GetValueOrDefault(fieldKey) : null;

    public static void Carry(object from, object to)
    {
        if (Notes.TryGetValue(from, out var notes)) foreach (var (k, v) in notes) Add(to, k, v);
    }
}
