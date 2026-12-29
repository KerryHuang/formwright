namespace DynamicModules.Domain.Text;

/// <summary>
/// 代碼格式的正規式（技術限制），全後端唯一定義處（#235）。五個樣式的字元集或最短長度不同，不可併用。
/// </summary>
public static class CodeFormats
{
    /// <summary>模組代碼，以及沿用同格式的應用程式 id、各種定義的 key：小寫英文開頭，其後小寫英文、數字、連字號，2 到 40 字。</summary>
    public const string ModuleKey = "^[a-z][a-z0-9-]{1,39}$";

    /// <summary>定義內清單項目的代號（簽核關卡／節點／連線、自動動作效果、帳本排除條件、部門）：字元同上，1 到 40 字。</summary>
    public const string ItemCode = "^[a-z][a-z0-9-]{0,39}$";

    /// <summary><see cref="ItemCode"/> 的字數上限；改格式時一起改（<c>NameI18nApiTests</c> 核對兩者一致）。</summary>
    public const int ItemCodeMax = 40;

    /// <summary>範本與套件的成員代號（區塊、欄位、群組、任務項目等）：小寫英文開頭，其後英文大小寫、數字、底線，1 到 40 字。</summary>
    public const string MemberCode = "^[a-z][a-zA-Z0-9_]{0,39}$";

    /// <summary><see cref="MemberCode"/> 的字數上限；同上。</summary>
    public const int MemberCodeMax = 40;

    /// <summary>範本與套件的選項代號：小寫英文開頭，其後小寫英文、數字、底線、連字號，1 到 40 字。</summary>
    public const string OptionCode = "^[a-z][a-z0-9_-]{0,39}$";

    /// <summary>自動動作效果的結果名稱（<c>as</c>）：小寫英文開頭，其後英文大小寫、數字（不含底線），1 到 40 字。</summary>
    public const string ResultName = "^[a-z][a-zA-Z0-9]{0,39}$";
}
