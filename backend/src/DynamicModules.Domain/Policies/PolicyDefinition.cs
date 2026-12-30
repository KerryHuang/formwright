using System.Globalization;
using System.Text.RegularExpressions;

namespace DynamicModules.Domain.Policies;

/// <summary>政策範圍：只限全系統，或全系統預設＋可模組覆寫。</summary>
public enum PolicyScope { System, Module }

/// <summary>模組覆寫適用哪種模組：一般模組、明細模組或兩者（System 範圍的政策用不到）。</summary>
public enum PolicyModuleTarget { Main, Detail, Any }

/// <summary>政策值的型別；值一律以標準字串存放，由型別解析。</summary>
public enum PolicyKind { Integer, Boolean, Choice, RoleSet, CodeList, Recipients, UtcOffset, CodeSet, HostList }

/// <summary>
/// 一個業務政策的登記項。<see cref="Min"/>／<see cref="Max"/> 是寫死的技術上下限（Integer 是數值，CodeList 是項目數）。
/// 標準字串：Integer 不帶符號的十進位；Boolean <c>true</c>／<c>false</c>；Choice 選項原字；
/// RoleSet 依選項順序、逗號分隔、可為空字串；UtcOffset 是 <c>+08:00</c> 這種固定偏移，必須是選項之一；CodeList 小寫、去前導點、去重保留首次順序、逗號分隔。
/// Recipients 是 <c>admins</c>、<c>group:&lt;id&gt;</c>、<c>user:&lt;userId&gt;</c> 的組合（逗號分隔、去重保留首次順序、項數 Min 到 Max），只檢查語法，存在與否由 Application 驗。
/// <see cref="Forbidden"/> 是 CodeList 的寫死黑名單（安全檢查）：含黑名單項目的值一律不合法。
/// <see cref="DynamicRecipients"/> 是 Recipients 另外允許的動態項目（維運設計 §17.2.5、O2-T15；例如 <c>ruleEditor</c>＝該規則的最後修改者），
/// 沒列的政策收到這些項目一律不合法。
/// <see cref="Target"/> 是模組覆寫適用的模組種類：模組政策清單只列適用的項目，不適用的不能覆寫。
/// <see cref="GroupsOnly"/> 的 Recipients 只收 <c>group:&lt;id&gt;</c>（帳號安全設計 T26：強制雙因素的群組），其他項目一律不合法。
/// CodeSet（多選代碼，MCP 設計 §6.4）：從 <see cref="Options"/> 挑任意幾個、依選項順序、逗號分隔、可為空；<see cref="Required"/> 是寫死的地板，
/// 一定要全部包含（少一個就不合法）。和 RoleSet 的差別只在地板，前端把地板項目顯示成勾選且不能取消。
/// HostList（主機名稱清單，mcp4 設計 §8.1、T-12）：小寫、去前後空白、去重保留首次順序、逗號分隔、項數 Min 到 Max；每項是網域名稱
/// （<c>^[a-z0-9-]+(\.[a-z0-9-]+)+$</c>、不超過 <see cref="HostItemMaxLength"/> 字），不收 IP、萬用字元、scheme 與埠。
/// <see cref="Edition"/> 是適用的版別（O3 設計 §12.4）：null 兩版都有、<see cref="OnPremEdition"/> 或 <see cref="CloudEdition"/>；
/// 政策清單只列目前版別適用的，不適用的不能設定（409 <c>policyNotApplicable</c>）。讀值的程式照讀，由工作自己先看版別。
/// </summary>
public sealed partial record PolicyDefinition(
    string Code,
    string Category,
    PolicyKind Kind,
    PolicyScope Scope,
    string Factory,
    int Min = 0,
    int Max = 0,
    IReadOnlyList<string>? Options = null,
    string? Unit = null,
    IReadOnlyList<string>? Forbidden = null,
    IReadOnlyList<string>? DynamicRecipients = null,
    PolicyModuleTarget Target = PolicyModuleTarget.Main,
    bool GroupsOnly = false,
    IReadOnlyList<string>? Required = null,
    string? Edition = null)
{
    /// <summary>版別代碼，與部署設定 <c>Ops:Edition</c> 的值相同。</summary>
    public const string OnPremEdition = "OnPrem", CloudEdition = "Cloud";

    /// <summary>這個政策在目前版別是否適用（<paramref name="edition"/> 是部署的版別）。</summary>
    public bool AppliesToEdition(string edition) => Edition is null || string.Equals(Edition, edition, StringComparison.Ordinal);

    /// <summary>收件人政策的動態項目：該規則的最後修改者（沒有就建立者；停用的略過）。</summary>
    public const string RuleEditor = "ruleEditor";

    public string SettingKey => $"policy.{Code}";

    /// <summary>當成時間間隔時依單位換算；單位不是分鐘或小時就丟例外，不猜。</summary>
    public TimeSpan ToInterval(int value) => Unit switch
    {
        "minutes" => TimeSpan.FromMinutes(value),
        "hours" => TimeSpan.FromHours(value),
        _ => throw new InvalidOperationException($"政策 {Code} 的單位「{Unit}」不能當間隔"),
    };

    /// <summary>這個政策的模組覆寫是否適用於這種模組（明細模組或一般模組）。</summary>
    public bool AppliesTo(bool isDetailModule) =>
        Target == PolicyModuleTarget.Any || (Target == PolicyModuleTarget.Detail) == isDetailModule;

    /// <summary>合法就回標準字串，否則 null。<paramref name="options"/> 是執行期的選項（語系類政策由 Application 提供已安裝語系），null 用 <see cref="Options"/>。</summary>
    public string? Normalize(string? raw, IReadOnlyList<string>? options = null)
    {
        var allowed = options ?? Options;
        if (raw is null) return null;
        switch (Kind)
        {
            case PolicyKind.Integer:
                return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= Min && n <= Max
                    ? n.ToString(CultureInfo.InvariantCulture)
                    : null;
            case PolicyKind.Boolean:
                return bool.TryParse(raw, out var b) && raw.Trim() == raw ? (b ? "true" : "false") : null;
            case PolicyKind.Choice:
            case PolicyKind.UtcOffset:
                return allowed is not null && allowed.Contains(raw, StringComparer.Ordinal) ? raw : null;
            case PolicyKind.RoleSet:
            {
                var list = allowed ?? [];
                var items = Split(raw);
                if (items.Any(i => !list.Contains(i, StringComparer.Ordinal))) return null;
                return string.Join(",", list.Where(o => items.Contains(o, StringComparer.Ordinal)));
            }
            case PolicyKind.CodeSet:
            {
                var list = allowed ?? [];
                var items = Split(raw);
                if (items.Any(i => !list.Contains(i, StringComparer.Ordinal))) return null;
                if ((Required ?? []).Any(r => !items.Contains(r, StringComparer.Ordinal))) return null;
                return string.Join(",", list.Where(o => items.Contains(o, StringComparer.Ordinal)));
            }
            case PolicyKind.CodeList:
            {
                var items = Split(raw).Select(CodeItem).ToList();
                if (items.Any(i => !ValidCode(i) || IsForbidden(i))) return null;
                var distinct = items.Distinct(StringComparer.Ordinal).ToList();
                return distinct.Count >= Min && distinct.Count <= Max ? string.Join(",", distinct) : null;
            }
            case PolicyKind.HostList:
            {
                var items = Split(raw).Select(i => i.ToLowerInvariant()).ToList();
                if (items.Any(i => !ValidHost(i))) return null;
                var distinct = items.Distinct(StringComparer.Ordinal).ToList();
                return distinct.Count >= Min && distinct.Count <= Max ? string.Join(",", distinct) : null;
            }
            case PolicyKind.Recipients:
            {
                var items = Split(raw).Select(i => DynamicRecipients is not null && DynamicRecipients.Contains(i, StringComparer.Ordinal) ? i : RecipientItem(i)).ToList();
                if (items.Any(i => i is null || (GroupsOnly && !i.StartsWith("group:", StringComparison.Ordinal)))) return null;
                var distinct = items.Select(i => i!).Distinct(StringComparer.Ordinal).ToList();
                return distinct.Count >= Min && distinct.Count <= Max ? string.Join(",", distinct) : null;
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// 給部署設定檔用：Integer 能解析就夾到上下限；CodeList 丟掉不合格項目、截到上限項數，不足下限回 null；其他型別等於 <see cref="Normalize"/>。
    /// </summary>
    public string? Clamp(string? raw)
    {
        if (raw is null) return null;
        switch (Kind)
        {
            case PolicyKind.Integer:
                return long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
                    ? Math.Clamp(n, Min, Max).ToString(CultureInfo.InvariantCulture)
                    : null;
            case PolicyKind.CodeList:
            {
                var items = Split(raw).Select(CodeItem).Where(i => ValidCode(i) && !IsForbidden(i))
                    .Distinct(StringComparer.Ordinal).Take(Max).ToList();
                return items.Count >= Min ? string.Join(",", items) : null;
            }
            default:
                return Normalize(raw);
        }
    }

    /// <summary>
    /// 讀取已存的值（資料庫或部署設定）用的正規化（mcp3 設計 §7.7、T-09）：和 <see cref="Normalize"/> 相同，只多一件事——
    /// CodeSet 的存值<b>只缺地板項目、其他都合法</b>時，補上地板當成合法。地板是之後才加的項目（例如新的工具進了地板），
    /// 之前存的值少了它們不是壞值；補上只會更嚴。缺地板之外還有別的問題照舊不合法。寫入（政策 API）仍用 <see cref="Normalize"/>，要求含地板。
    /// </summary>
    public string? NormalizeStored(string? raw, IReadOnlyList<string>? options = null)
    {
        var normal = Normalize(raw, options);
        if (normal is not null || raw is null || Kind != PolicyKind.CodeSet || Required is not { Count: > 0 } floor) return normal;
        return Normalize(raw + "," + string.Join(",", floor), options);
    }

    /// <summary>CodeList 的項目（不分大小寫、可帶前導點）是否在寫死黑名單內。</summary>
    public bool IsForbidden(string item) =>
        Forbidden is not null && Forbidden.Contains(CodeItem(item), StringComparer.Ordinal);

    /// <summary>原始值中落在黑名單的項目（正規化後、去重），訊息列出被拒的項目用。</summary>
    public IReadOnlyList<string> ForbiddenIn(string raw) =>
        Split(raw).Select(CodeItem).Where(IsForbidden).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Recipients 標準字串拆成項目（逗號切開，不用字串包含，<c>group:1</c> 不會誤中 <c>group:12</c>）；空字串回空清單。</summary>
    public static IReadOnlyList<string> RecipientItems(string normalized) =>
        normalized.Length == 0 ? [] : normalized.Split(',');

    /// <summary>單一收件人項目語法正確回標準寫法，否則 null。</summary>
    private static string? RecipientItem(string item)
    {
        if (item == "admins") return item;
        if (item.StartsWith("group:", StringComparison.Ordinal))
            return long.TryParse(item.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
                ? "group:" + id.ToString(CultureInfo.InvariantCulture)
                : null;
        if (item.StartsWith("user:", StringComparison.Ordinal))
        {
            var userId = item[5..].ToLowerInvariant();
            return UserIdPattern().IsMatch(userId) ? "user:" + userId : null;
        }
        return null;
    }

    /// <summary>與 Application 的 <c>CreateUserValidator.IdPattern</c> 同步（Domain 不能參照 Application）；兩邊改動要一起改。</summary>
    [GeneratedRegex(@"^[a-z0-9._-]{2,50}\z")]
    private static partial Regex UserIdPattern();

    private static List<string> Split(string raw) =>
        raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    private static string CodeItem(string item) => item.TrimStart('.').ToLowerInvariant();

    /// <summary>CodeList 單一項目的長度上限（技術限制）；訊息與檢查共用。</summary>
    public const int CodeItemMaxLength = 10;

    [GeneratedRegex("^[a-z0-9]+$")]
    private static partial Regex CodePattern();

    private static bool ValidCode(string item) => item.Length <= CodeItemMaxLength && CodePattern().IsMatch(item);

    /// <summary>HostList 單一項目的長度上限（DNS 名稱上限，技術限制）；訊息與檢查共用。</summary>
    public const int HostItemMaxLength = 253;

    // 網域名稱：至少兩段，每段英數與連字號；全是數字的最後一段（IPv4）另外擋
    [GeneratedRegex(@"^[a-z0-9-]+(\.[a-z0-9-]+)+\z")]
    private static partial Regex HostPattern();

    private static bool ValidHost(string item) =>
        item.Length <= HostItemMaxLength && HostPattern().IsMatch(item) && !item[(item.LastIndexOf('.') + 1)..].All(char.IsAsciiDigit);
}
