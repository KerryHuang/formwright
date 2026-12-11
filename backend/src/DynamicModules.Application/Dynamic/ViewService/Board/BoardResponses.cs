using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService.Data;

namespace DynamicModules.Application.Dynamic.ViewService.Board;

/// <summary>
/// 記錄看板（階段 5 設計 §6.5）。GroupByKey 是拖拉時要送進 <c>PUT records/{id}</c> 的欄位鍵；Transitions 只在依狀態欄分欄時有值；
/// Truncated 為 true 時有欄被併入「其他」，TruncatedMessage 是提示文字。CanEdit 為 false 時整個看板都不能拖。
/// </summary>
public record BoardResponse(
    long GroupBy, string GroupByKey, IReadOnlyList<long> CardFields, long? ColorBy, IReadOnlyList<BoardColumn> Columns,
    IReadOnlyList<BoardTransition>? Transitions, bool Truncated, string? TruncatedMessage, int PageSize, bool CanEdit);

/// <summary>
/// 一欄：Kind 是 value（某個值）、none（未指定）、other（其他：選項範圍外、停用且被併入、超過欄數上限的值；唯讀）。
/// Title 是值的顯示名稱（none、other 為 null，由畫面用自己的文字）；TitleState 只在參照分欄時有值（ok／restricted／missing），看不到的被參照記錄不帶標題。
/// Value 是放到這一欄時分欄欄位要寫入的值；Next 是下一頁的游標，沒有下一頁為 null。
/// Droppable 是「不看來源卡片」能不能放進這一欄；依狀態分欄時實際能不能放以 <see cref="BoardTransition"/> 為準。
/// </summary>
public record BoardColumn(
    string Key, string Kind, string? Title, string? TitleState, string? Color, JsonElement? Value, bool Inactive, int Total,
    IReadOnlyList<BoardCard> Cards, string? Next, bool Droppable, string? BlockedReason, string? BlockedMessage);

/// <summary>卡片：記錄只帶卡片要顯示的欄位（分欄、卡片、顏色欄位），遮罩與清單相同；CanMove 為 false 時不能拖。</summary>
public record BoardCard(DynamicRecordResponse Record, bool CanMove);

/// <summary>狀態轉移 From → To（選項值 opt_&lt;id&gt;）對目前使用者能不能放下；Reason 是原因碼（見 <see cref="BoardReasons"/>）。</summary>
public record BoardTransition(string From, string To, bool Droppable, string? Reason, string? Message);

/// <summary>某一欄的下一頁；Reset 為 true 時欄裡的資料在上一頁之後變了，Cards 是目前的第一頁，前端要整欄換掉而不是接在後面。</summary>
public record BoardColumnPage(string Key, int Total, IReadOnlyList<BoardCard> Cards, string? Next, bool Reset = false);

/// <summary>不能放下的原因碼（前端依它決定提示，判斷以後端為準，D-04）。</summary>
public static class BoardReasons
{
    public const string Auto = "auto";
    public const string NeedsApproval = "needsApproval";
    public const string NotPermitted = "notPermitted";
    public const string NoTransition = "noTransition";
    public const string ReadOnly = "readOnly";
    public const string Inactive = "inactive";
    public const string Required = "required";
    public const string Restricted = "restricted";
}
