using System.Text.Json;

namespace DynamicModules.Domain.ValueObjects;

/// <summary>記錄裡存的欄位值算不算「有資料」。簽核鎖定守衛與刪除檢查共用，兩邊判斷必須一致。</summary>
public static class StoredValue
{
    /// <summary>空值：null、空白字串、空陣列；數字 0 與 false 是有值。</summary>
    public static bool IsEmpty(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => true,
        JsonValueKind.String => string.IsNullOrWhiteSpace(v.GetString()),
        JsonValueKind.Array => v.GetArrayLength() == 0,
        _ => false
    };
}
