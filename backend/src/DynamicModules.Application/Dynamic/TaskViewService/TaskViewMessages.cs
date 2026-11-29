using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.TaskViewService;

public static class TaskViewMessages
{
    public const string NotFound = "這個看板已刪除或不再分享給你";
    public static string TooManyShares(int max) => $"每個看板最多分享給 {max} 個對象";
    public const string ShareKindInvalid = "分享對象的種類必須是使用者、群組或部門";
    public const string ShareTargetMissing = "分享對象不存在";
    public const string SourceBoth = "只能帶看板 Id 或看板設定其中一個";

    // 依檢視種類挑字：看板與甘特圖各一組（看板設計 §11.5.2.7，GT-T9）；名稱訊息兩組都是四語
    private static bool IsGantt(string kind) => kind == TaskViewKinds.Gantt;

    public static MessageRef NameRequiredOf(string kind) =>
        MessageRef.Of(IsGantt(kind) ? MessageText.TaskGanttNameRequired : MessageText.TaskBoardNameRequired);

    /// <summary>名稱主詞（必填語系訊息用：「看板名稱必須有越南文」）。</summary>
    public static MessageRef NameSubjectOf(string kind) => MessageRef.Of(IsGantt(kind) ? MessageText.SubjectGanttName : MessageText.SubjectBoardName);

    public static MessageRef NameTooLongOf(string kind, int max) =>
        MessageRef.Of(IsGantt(kind) ? MessageText.TaskGanttNameTooLong : MessageText.TaskBoardNameTooLong, max);

    public static MessageRef TooManySharesOf(string kind, int max) =>
        IsGantt(kind) ? MessageRef.Of(MessageText.TaskGanttTooManyShares, max) : MessageRef.Literal(TooManyShares(max));
}
