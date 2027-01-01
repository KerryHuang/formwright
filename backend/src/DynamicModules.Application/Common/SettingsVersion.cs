using System.Globalization;

namespace DynamicModules.Application.Common;

/// <summary>
/// 單列設定的版本（寄信設定 #601、告警通道與健康檢查 #625）：讀取時帶出、儲存時原樣送回，不符就是別人先存過。
/// 只由修改時間算，不含任何欄位內容：看版本只知道有人存過，推不出改了什麼。還沒存過（或升級帶入、沒有修改時間）是 "0"。
/// </summary>
public static class SettingsVersion
{
    public static string Of(DateTime? modifiedUtc) => (modifiedUtc?.Ticks ?? 0).ToString(CultureInfo.InvariantCulture);

    /// <summary>這次儲存要記的修改時間：一定比上一次晚（資料庫只存到微秒），同一刻連存兩次版本也不同。</summary>
    public static DateTime Next(DateTime? lastUtc, DateTime nowUtc)
    {
        var now = StorageTime.ToMicroseconds(nowUtc);
        return lastUtc is { } last && now.Ticks <= last.Ticks ? new DateTime(last.Ticks, DateTimeKind.Utc).AddMicroseconds(1) : now;
    }
}
