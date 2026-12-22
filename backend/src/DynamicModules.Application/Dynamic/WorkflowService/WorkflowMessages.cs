using DynamicModules.Application.Common;

namespace DynamicModules.Application.Dynamic.WorkflowService;

/// <summary>流程設計存檔的訊息；上限是政策 A16（design.maxWorkflowStates／maxWorkflowTransitions）的生效值。</summary>
public static class WorkflowMessages
{
    public static string States(int max) => MessageText.Get(null, MessageText.WorkflowStatesInvalid, max);

    public const string ModuleKind = "明細模組與擴充模組不能設定狀態流程";
    public const string StatusField = "狀態欄位必須是本模組啟用中的單選下拉欄位";
    public const string StatusFieldReadOnly = "狀態欄位不能設為唯讀，否則沒有人能轉移狀態";
    public const string InitialNotListed = "起始狀態必須是狀態清單內的狀態";
    public const string NoMatchInvalid = "沒有流程符合時的處理只能是 block 或 direct";

    /// <summary>轉換的兩端、重複、群組錯誤；條數超過上限改用 <see cref="TooManyTransitions"/>。</summary>
    public const string Transitions = "轉移的兩端必須是不同的狀態、不重複，群組必須存在";

    /// <summary>刪群組被擋：它是這些轉移唯一能推進的群組（#534）；每項是「模組：起 → 迄」。</summary>
    public static string OnlyGroupOfTransitions(IEnumerable<string> transitions) =>
        $"這個群組是下列狀態轉移唯一能推進的群組，刪除後有修改權限的人都能推進，請先到狀態流程改選群組：{string.Join("、", transitions)}";

    /// <summary>轉換條數超過上限（四語，使用者 2026-11-20 裁決另給帶上限的訊息）。</summary>
    public static MessageRef TooManyTransitions(int max) => MessageRef.Of(MessageText.WorkflowTooManyTransitions, max);

    /// <summary>狀態已有記錄時改取消類旗標（pb1 D-05）；D-04 的兩句由 <see cref="WorkflowSaveValidator.CancelledRuleErrors"/> 給鍵。</summary>
    public static MessageRef CancelledHasRecords => MessageRef.Of(MessageText.WorkflowCancelledHasRecords);
}
