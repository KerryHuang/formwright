using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Authorization;

/// <summary>
/// 範圍物件：哪些記錄在資料範圍內（HRM 設計 §8.4，取代只能表達「擁有者集合」的 OwnerUserIds）。
/// 形狀是「子句的交集」：每個子句是一組條件項的聯集；沒有子句＝不限（全部）；有一個空子句＝一筆都沒有。
/// 群組範圍各自展開成條件項後聯集成一個子句；兩個動作的範圍同時成立（例：讀取且列印匯出）就把子句接起來。
/// 條件項型別刻意開放：對外存取的外部範圍、群組讀取條件由後續段新增型別，Persistence 的翻譯遇到不認得的型別一律拋錯（不放行）。
/// 清單、報表組 SQL 述詞；單筆檢查一律在資料庫判斷、不在記憶體判斷（主控決定 T-02）：只判斷可見性經 <c>IRecordRepository.ListVisibleIdsAsync</c>，
/// 要同時取那筆的值回應讀者時經 <c>IRecordRepository.ListInScopeAsync</c>（範圍與取值同一次查詢，#525）。
/// </summary>
public sealed class RecordScope
{
    private RecordScope(IReadOnlyList<IReadOnlyList<ScopeTerm>> clauses) => Clauses = clauses;

    /// <summary>子句；全部成立才在範圍內。</summary>
    public IReadOnlyList<IReadOnlyList<ScopeTerm>> Clauses { get; }

    /// <summary>不限（全部）。</summary>
    public static RecordScope All { get; } = new([]);

    /// <summary>一筆都沒有。</summary>
    public static RecordScope None { get; } = new([Array.Empty<ScopeTerm>()]);

    public bool IsAll => Clauses.Count == 0;

    /// <summary>單一子句：任一條件項成立即在範圍內；沒有條件項就是 <see cref="None"/>。</summary>
    public static RecordScope AnyOf(IEnumerable<ScopeTerm> terms) => new([terms.ToList()]);

    /// <summary>建立者在集合內（舊的擁有者集合；集合空的是 <see cref="None"/>）。</summary>
    public static RecordScope Owners(IEnumerable<string> userIds) => AnyOf([new OwnerIn(userIds.ToHashSet(StringComparer.Ordinal))]);

    /// <summary>兩個範圍同時成立。</summary>
    public RecordScope And(RecordScope other) =>
        IsAll ? other : other.IsAll ? this : new([.. Clauses, .. other.Clauses]);

    /// <summary>穩定的文字形式（權限雜湊用）：相同範圍得到相同文字。</summary>
    public string Canonical() =>
        IsAll ? "*" : string.Join("&", Clauses.Select(c => "(" + string.Join("|", c.Select(t => t.Canonical()).Order(StringComparer.Ordinal)) + ")")
            .Order(StringComparer.Ordinal));

    public override string ToString() => Canonical();
}

/// <summary>範圍條件項；新增型別時 Persistence 的翻譯（清單 SQL、報表 SQL、EF 述詞）要一起補，否則拋錯。</summary>
public abstract record ScopeTerm
{
    public abstract string Canonical();

    protected static string Join(IEnumerable<string> keys) => string.Join(",", keys.Order(StringComparer.Ordinal));
}

/// <summary>記錄的建立者（OwnerUserId）在集合內：主體是建立者時用（沒宣告記錄主體的模組）。</summary>
public sealed record OwnerIn(IReadOnlySet<string> UserIds) : ScopeTerm
{
    public override string Canonical() => $"o[{Join(UserIds)}]";
}

/// <summary>記錄本身某個欄位的索引鍵（<c>Dynamic_RecordIndex.RefKey</c>）在集合內：主體人員或部門是本模組的欄位時用。</summary>
public sealed record FieldIn(long FieldId, IReadOnlySet<string> Keys) : ScopeTerm
{
    public override string Canonical() => $"f{FieldId}[{Join(Keys)}]";
}

/// <summary>
/// 記錄某個參照欄位指向的目標記錄（屬 <paramref name="TargetModuleId"/>、未刪除），其欄位 <paramref name="TargetFieldId"/> 的索引鍵在集合內：
/// 主體人員經參照取得時用（只准一層，主控決定 T-04）。
/// </summary>
public sealed record RefFieldIn(long FieldId, long TargetModuleId, long TargetFieldId, IReadOnlySet<string> Keys) : ScopeTerm
{
    public override string Canonical() => $"r{FieldId}>{TargetModuleId}.{TargetFieldId}[{Join(Keys)}]";
}

/// <summary>
/// 明細列經表頭判斷：明細欄位 <paramref name="LinkFieldId"/> 指向的表頭記錄屬於 <paramref name="ParentModuleKey"/> 模組、未刪除、在 <paramref name="Parent"/> 範圍內。
/// 明細的資料範圍取表頭（表頭宣告了記錄主體時，主體條件只在表頭記錄上成立），由 <see cref="RecordScopes.ThroughParent"/> 產生。
/// 上層所屬模組一律在查詢裡確認（#539 修正第三輪）：參照錯指到別的模組的記錄時不成立，不因那筆剛好符合範圍就放行。
/// </summary>
/// <param name="AllowDeletedParent">上層已刪除也算（只略過刪除判斷，範圍照查）；只給說明「這次剛刪的列」用，清單與報表不接受。</param>
public sealed record ParentIn(long LinkFieldId, string ParentModuleKey, RecordScope Parent, bool AllowDeletedParent = false) : ScopeTerm
{
    public override string Canonical() => $"p{LinkFieldId}{(AllowDeletedParent ? "!" : "")}>{ParentModuleKey}<{Parent.Canonical()}>";
}

public static class RecordScopes
{
    /// <summary>
    /// 把表頭的範圍改成套在明細列上的範圍。只有建立者條件時照用（明細列的建立者沿用表頭，DetailWriter），
    /// 有其他條件項就經明細欄位 <paramref name="link"/> 回到表頭判斷（表頭模組取自 <paramref name="link"/> 的參照目標）。
    /// </summary>
    public static RecordScope ThroughParent(this RecordScope header, Field link) =>
        header.IsAll || header.Clauses.All(c => c.All(t => t is OwnerIn)) ? header
            : RecordScope.AnyOf([Parent(link, header)]);

    /// <summary>
    /// 同 <see cref="ThroughParent"/>，但一律經明細欄位回到上層記錄判斷（#539 修正第二輪）：範圍不限或只有建立者條件時也查上層記錄
    /// 屬於 <paramref name="link"/> 參照的模組、未刪除且在 <paramref name="header"/> 範圍內，建立者比對的是上層記錄的建立者。讀者要拿明細列的值回應、
    /// 需要證明查詢當下上層記錄仍存在且讀得到時用；表頭已刪除、明細沒有上層參照、參照錯指別的模組、只改了表頭主體而明細建立者沒跟著改的列都不成立。
    /// 多層子表把上一層的結果再傳進來（或用 <c>DetailChain</c> 從根表頭一路套下來）。
    /// </summary>
    public static RecordScope UnderParent(this RecordScope header, Field link, bool allowDeletedParent = false) =>
        RecordScope.AnyOf([Parent(link, header) with { AllowDeletedParent = allowDeletedParent }]);

    /// <summary>上層模組鍵取自明細欄位的參照目標；不是參照動態模組的欄位時鍵是空字串，查不到任何上層（fail closed）。</summary>
    private static ParentIn Parent(Field link, RecordScope header) =>
        new(link.Id, link.Config.RefTarget is { Kind: ReferenceTarget.ModuleKind } t ? t.Key : "", header);
}
