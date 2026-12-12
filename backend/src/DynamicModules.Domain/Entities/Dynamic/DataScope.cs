namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 群組對模組的資料範圍。範圍之間是偏序、不是全序（HRM 設計 §8.1）：比大小一律走 <see cref="DataScopeOrder.Covers"/>，
/// 不用列舉值比大小（同群組與本部門系列互不包含）。
/// </summary>
public enum DataScope { Own, Group, All, Department, DepartmentTree }

/// <summary>
/// 資料範圍的偏序（HRM 設計 §8.1，H-07）：本人 ≤ 同群組 ≤ 全部；本人 ≤ 本部門 ≤ 本部門含下級 ≤ 全部；同群組與本部門系列互不包含。
/// 屬可寫死清單（安全與權限）：不可比較時呼叫端一律當「不包含」（fail closed）。
/// </summary>
public static class DataScopeOrder
{
    /// <summary>a 是否涵蓋 b（a ⊇ b）。</summary>
    public static bool Covers(DataScope a, DataScope b) => a == b || a switch
    {
        DataScope.All => true,
        DataScope.Group => b == DataScope.Own,
        DataScope.Department => b == DataScope.Own,
        DataScope.DepartmentTree => b is DataScope.Own or DataScope.Department,
        _ => false
    };

    /// <summary>
    /// 一組範圍裡涵蓋其他全部的那一個（最寬）；彼此不可比較時回 null。只用來顯示或當雜湊，可見集合一律看範圍物件。
    /// </summary>
    public static DataScope? Widest(IReadOnlyCollection<DataScope> scopes)
    {
        foreach (var s in scopes)
            if (scopes.All(o => Covers(s, o))) return s;
        return null;
    }

    /// <summary>
    /// 一組範圍的極大元素：去掉被別的範圍涵蓋的，剩下彼此不可比較的那幾個（依列舉值排序）。聯集和原來那組相同，
    /// 用在要保留多個來源授權的地方（共用主檔的逐動作範圍，hr1b 審查 r1 必修 4），不把不可比較的聯集壓成一個值。
    /// </summary>
    public static IReadOnlyList<DataScope> Maximal(IEnumerable<DataScope> scopes)
    {
        var distinct = scopes.Distinct().ToList();
        return distinct.Where(s => !distinct.Any(o => o != s && Covers(o, s))).Order().ToList();
    }

    /// <summary>a 範圍的每一筆都在 b 的聯集裡：a 的每個範圍都被 b 的某一個涵蓋（充分條件；不可比較就當不包含）。</summary>
    public static bool AllCovered(IEnumerable<DataScope> a, IReadOnlyCollection<DataScope> b) =>
        a.All(x => b.Any(y => Covers(y, x)));

    /// <summary>
    /// 只能存一個範圍值的地方（共用主檔的逐動作授權列、套件升級的權限項）合併兩個範圍：可比較取較寬；
    /// 不可比較時保留 a（不擴大成「全部」，fail closed）。
    /// </summary>
    public static DataScope Wider(DataScope a, DataScope b) => Covers(b, a) && !Covers(a, b) ? b : a;

    /// <summary>一串範圍依 <see cref="Wider"/> 合併（空的回 <paramref name="empty"/>）。</summary>
    public static DataScope Widest(IEnumerable<DataScope> scopes, DataScope empty) =>
        scopes.Aggregate((DataScope?)null, (acc, s) => acc is { } a ? Wider(a, s) : s) ?? empty;
}
