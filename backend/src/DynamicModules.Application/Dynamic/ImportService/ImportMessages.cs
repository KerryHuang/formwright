using System.Globalization;
using DynamicModules.Application.Common;

namespace DynamicModules.Application.Dynamic.ImportService;

/// <summary>匯入的檔案層級訊息；上限是政策 A21（import.maxRows、import.maxFileBytes）的生效值。</summary>
public static class ImportMessages
{
    public static string TooManyRows(int max) => $"一次最多匯入 {max} 筆";

    /// <summary>欄位屬於已關閉的積木包（409）；看不到那個欄位的人只收到通用訊息，回應內容同 WebAPI 的例外轉換。</summary>
    public static ServiceResult Frozen(Common.Security.FrozenFieldException frozen) =>
        frozen.Visible ? ServiceResult.ConflictWith(frozen.Text, new { fieldId = frozen.FieldId, lockedBy = frozen.AppKey }) : ServiceResult.Conflict(frozen.Text);

    /// <summary>以 MB 顯示（1048576 → 1 MB、524288 → 0.5 MB）；上限小到兩位小數會變成 0 時多顯示幾位（2048 → 0.001953 MB）。</summary>
    public static MessageRef FileTooLarge(long maxBytes) => MessageRef.Of(MessageText.ImportFileTooLarge, Megabytes(maxBytes));

    public static string Megabytes(long bytes) =>
        (bytes / 1048576m).ToString(bytes < 10486 ? "0.######" : "0.##", CultureInfo.InvariantCulture);
}
