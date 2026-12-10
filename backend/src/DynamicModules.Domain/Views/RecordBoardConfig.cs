using System.Text.Json;
using System.Text.Json.Serialization;

namespace DynamicModules.Domain.Views;

/// <summary>
/// 記錄看板設定（存進 Dynamic_ListView.ConfigJson，camelCase，階段 5 設計 §6.2）。
/// 寫入用 <see cref="Parse"/>：未知屬性、型別錯誤、值不合法都回錯誤；讀取用 <see cref="Read"/>：存過的設定一定經過 Parse，
/// 解析不了回 null（呼叫端當成設定失效處理，不猜預設值）。欄位要存在、型別合不合由應用層依模組 metadata 檢查。
/// </summary>
/// <param name="GroupBy">分欄欄位 Id：狀態（有狀態流程的單選）、單選、使用者、參照。</param>
/// <param name="CardFields">卡片上除標題外顯示的欄位 Id，最多 <see cref="MaxCardFields"/> 個。</param>
/// <param name="ColorBy">選填：單選欄位，卡片左緣用該選項顏色。</param>
/// <param name="HideEmptyColumns">沒有卡片的欄不顯示；null 等於 false。</param>
/// <param name="ColumnOrder">只對使用者、參照分欄有效：count（卡數多到少，出廠）或 title；null 等於 count。</param>
public sealed record RecordBoardConfig(
    int Version, long GroupBy, List<long>? CardFields = null, long? ColorBy = null, bool? HideEmptyColumns = null, string? ColumnOrder = null)
{
    public const int CurrentVersion = 1;

    /// <summary>卡片顯示欄位上限：畫面呈現限制（階段 5 設計 §27 可寫死清單）。</summary>
    public const int MaxCardFields = 6;

    public const string OrderByCount = "count", OrderByTitle = "title";
    public static readonly IReadOnlyList<string> ColumnOrders = [OrderByCount, OrderByTitle];

    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public IReadOnlyList<long> Cards => CardFields ?? [];
    public bool HidesEmpty => HideEmptyColumns == true;
    public bool OrdersByTitle => ColumnOrder == OrderByTitle;

    public string Serialize() => JsonSerializer.Serialize(this, Strict);

    /// <summary>寫入前的格式檢查；有錯時 Config 是 null。卡片欄位數超過上限另回 <c>TooManyCardFields</c>（訊息由呼叫端依語系組）。</summary>
    public static (RecordBoardConfig? Config, string? Error, bool TooManyCardFields) Parse(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object) return (null, "看板設定要是物件", false);
        if (!json.TryGetProperty("groupBy", out var g) || g.ValueKind != JsonValueKind.Number)
            return (null, "看板設定要指定分欄欄位 groupBy", false);
        RecordBoardConfig? config;
        try { config = json.Deserialize<RecordBoardConfig>(Strict); }
        catch (JsonException e) { return (null, $"看板設定有不認得的屬性或格式不正確（{e.Path}）", false); }
        if (config is null) return (null, "看板設定必填", false);
        if (config.Version != CurrentVersion) return (null, $"看板設定的 version 只能是 {CurrentVersion}", false);
        if (config.ColumnOrder is { } order && !ColumnOrders.Contains(order)) return (null, "columnOrder 只能是 count 或 title", false);
        if (config.CardFields is { } cards && cards.Distinct().Count() != cards.Count) return (null, "卡片欄位不能重複", false);
        if (config.Cards.Count > MaxCardFields) return (null, null, true);
        return (config, null, false);
    }

    /// <summary>讀取存過的設定；格式不對回 null。</summary>
    public static RecordBoardConfig? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Parse(doc.RootElement).Config;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
