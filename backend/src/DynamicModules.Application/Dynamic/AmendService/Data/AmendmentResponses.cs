namespace DynamicModules.Application.Dynamic.AmendService.Data;

/// <summary>記錄回應裡目前未結束的變更（s2f 設計 §4.7）。</summary>
public sealed record AmendmentSummary(int Seq, string? Reason, string OpenedUserId, string OpenedUserName, DateTime OpenedTime);

/// <summary>變更紀錄清單的一筆；ClosedTo 是結束時轉到的狀態名稱。</summary>
public sealed record RecordAmendmentResponse(
    int Seq, string? Reason, string OpenedUserId, string OpenedUserName, DateTime OpenedTime,
    string? ClosedUserId, string? ClosedUserName, DateTime? ClosedTime, string? ClosedTo, bool ClosedByCancel, AmendmentDiffResponse? Diff);

public sealed record AmendmentDiffResponse(List<AmendmentFieldText> Header, List<AmendmentLineText> Lines, bool NotifyGroupsEmpty);

/// <summary>Masked：價格保護的欄位而讀者沒有價格權限，兩個文字都是 null。</summary>
public sealed record AmendmentFieldText(string FieldKey, string FieldLabel, string? OldText, string? NewText, bool Masked);

/// <summary>Kind：added、removed、modified。</summary>
public sealed record AmendmentLineText(string ModuleKey, long RowId, int Seq, string? Title, string Kind, List<AmendmentFieldText> Fields);
