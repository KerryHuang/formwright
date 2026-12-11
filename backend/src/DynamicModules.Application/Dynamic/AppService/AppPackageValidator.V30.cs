using System.Text.Json;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 29（s3c1，s3c 設計 §11.1）：文字欄位 config.pattern（K-10）、明細公式引用表頭 {$parent.欄位}（K-03）、
// 應用程式積木包的 seedRecords（K-12，驗證在 V19 SeedRecordShapes）、事件 set 的 chain 與 lookup（K-02）、效果的 lines（K-01）；
// 事件的新鍵經 AppEffectsCodec 轉成設計器輸入，引用檢查在 V4，結構與語意在開啟時由 EventValidator 驗。
// 28 以下帶了新鍵或新寫法整份拒絕（AppJson.Format29KeysInOlderFormat）。
public static partial class AppPackageValidator
{
    public const int CoreOneFormatVersion = 29;

    /// <summary>格式樣式：字串、只給文字欄位、NonBacktracking 編譯得過且不超過長度上限（技術限制，設計 §21）。</summary>
    private static void PatternShape(string at, TemplateField f, JsonElement value, List<string> errors)
    {
        if (value.ValueKind != JsonValueKind.String) { errors.Add($"{at}: config.pattern 要寫字串"); return; }
        if (f.Type != FieldType.Text) errors.Add($"{at}: config.pattern 只能用在文字欄位");
        else if (!Domain.Text.TextPattern.IsValid(value.GetString()))
            errors.Add($"{at}: config.pattern 要是 {Domain.Text.TextPattern.MaxLength} 字以內的有效規則運算式（不支援回溯參照與環視）");
    }
}
