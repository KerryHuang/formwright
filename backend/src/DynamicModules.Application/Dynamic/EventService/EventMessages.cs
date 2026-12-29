namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>連動事件的上限訊息；上限是政策 A22（event.*）的生效值。</summary>
public static class EventMessages
{
    /// <summary>設計器新增或修改事件時，觸發條件是自動轉移（s2e §4.9 驗證第 4 條，驗證器內的中文字串）。</summary>
    public const string TriggeredByAutoTransition = "這個觸發條件是自動轉移，系統依數量切換時不會觸發事件";

    public static string TooManyEffects(int max) => $"效果至少 1 個、至多 {max} 個";
    public static string TooManyEvents(int max) => $"每個來源模組至多 {max} 個自動動作";
    public static string TooDeep(int max) => $"自動動作串聯過深（上限 {max} 層）";
    /// <summary>超過寫入上限的代碼：外層（計畫執行）據此換成自己的說明。</summary>
    public const string WriteLimitCode = "EventWriteLimit";
    public static string TooManyWrites(int max) => $"自動動作寫入的記錄超過 {max} 筆，請縮小範圍";
    public static string TooManyEachRows(int max) => $"明細列超過 {max} 列，無法產生連動記錄";
}
