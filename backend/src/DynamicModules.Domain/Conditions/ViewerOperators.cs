using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;

namespace DynamicModules.Domain.Conditions;

/// <summary>讀者是誰、哪些帳號啟用中；清單與報表篩選的 <see cref="ViewerOperators"/> 依它改寫。</summary>
public sealed record ConditionViewer(string UserId, IReadOnlySet<string> ActiveUserIds)
{
    /// <summary>存檔驗證用（檢視、套件安裝）：只驗格式，存的是原始條件，每次查詢再依當下讀者改寫。</summary>
    public static readonly ConditionViewer ForValidation = new(ViewerOperators.NoUser, new HashSet<string>());
}

/// <summary>
/// 只在清單、檢視、報表篩選可用的使用者欄位運算子（HRM 設計 §8.5，H-09；清單見 shared/list-filter-operators.json）：
/// <c>isMe</c>「是我」與 <c>userActive</c>「帳號啟用中」。執行前依讀者與當下帳號狀態改寫成一般的 in，之後的 SQL 與記憶體路徑都只看到 in；
/// 規則、檢查、事件等沒有讀者的用途不收（fail closed）。
/// </summary>
public static class ViewerOperators
{
    public static readonly IReadOnlyList<FilterOperator> ForUser = [FilterOperator.IsMe, FilterOperator.UserActive];

    /// <summary>不會是任何使用者代碼的 RefKey：集合為空時用它，避免產生空的 IN ()。</summary>
    public const string NoUser = "";

    public static bool Applies(Field field, FilterOperator op) => field.Type == FieldType.User && ForUser.Contains(op);

    /// <summary>改寫後 in 的值（RefKey）；<paramref name="active"/> 只在 userActive 用。</summary>
    public static IReadOnlyList<string> Keys(FilterOperator op, bool active, ConditionViewer viewer, IReadOnlySet<string> allUserIds)
    {
        List<string> keys = op == FilterOperator.IsMe
            ? [viewer.UserId]
            : allUserIds.Where(u => viewer.ActiveUserIds.Contains(u) == active).OrderBy(u => u, StringComparer.Ordinal).ToList();
        return keys.Count == 0 ? [NoUser] : keys;
    }

    public static IReadOnlyList<IndexValue> Index(IEnumerable<string> keys) => keys.Select(k => new IndexValue(0, null, null, null, k)).ToList();
}
