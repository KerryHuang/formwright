using System.Globalization;
using System.Text.Json;
using DynamicModules.Domain.Policies;

namespace DynamicModules.Application.Dynamic.PolicyService;

/// <summary>
/// 系統政策一列。Value 沒設時為 null（序列化時省略）；Min／Max 只在 Integer、CodeList、Recipients、HostList，Options 只在 Choice、RoleSet、UtcOffset；
/// DynamicRecipients 只在允許動態收件人的政策（<c>ops.configIssueRecipients</c> 的 <c>ruleEditor</c>，維運設計 §17.2.5）；
/// GroupsOnly 只在只收群組的收件人政策（<c>auth.twoFactorGroups</c>，帳號安全設計 T26），政策頁的選項只列群組。
/// Required 只在多選代碼（CodeSet）：寫死的地板項目，政策頁顯示成勾選且不能取消（MCP 設計 §6.4）。
/// </summary>
public sealed record SystemPolicyResponse(
    string Code, string Category, PolicyKind Kind, PolicyScope Scope, string? Unit, int? Min, int? Max, IReadOnlyList<string>? Options,
    JsonElement Factory, JsonElement? Value, JsonElement Effective, IReadOnlyList<string>? DynamicRecipients = null, bool? GroupsOnly = null,
    IReadOnlyList<string>? Required = null);

/// <summary>模組政策一列。SystemValue 是全系統生效值（全系統值或出廠值）；Override 沒設時為 null。</summary>
public sealed record ModulePolicyResponse(
    string Code, string Category, PolicyKind Kind, string? Unit, int? Min, int? Max, IReadOnlyList<string>? Options,
    JsonElement SystemValue, JsonElement? Override, JsonElement Effective);

/// <summary>
/// 全部政策（含 system 範圍）的生效值，以代碼為鍵；<c>Locales</c> 是全部已安裝語系（含沒啟用的，政策頁的選項自稱用；語系包 i4a 計畫判斷 13）。
/// </summary>
public sealed record EffectivePoliciesResponse(string? ModuleKey, IReadOnlyDictionary<string, JsonElement> Values, IReadOnlyList<Common.LocaleInfoResponse> Locales);

/// <summary>政策標準字串與 API JSON 值之間的轉換。</summary>
public static class PolicyJson
{
    public static JsonElement ToJson(PolicyDefinition def, string canonical) => def.Kind switch
    {
        PolicyKind.Integer => JsonSerializer.SerializeToElement(int.Parse(canonical, NumberStyles.None, CultureInfo.InvariantCulture)),
        PolicyKind.Boolean => JsonSerializer.SerializeToElement(canonical == "true"),
        PolicyKind.Choice => JsonSerializer.SerializeToElement(canonical),
        PolicyKind.UtcOffset => JsonSerializer.SerializeToElement(canonical),
        _ => JsonSerializer.SerializeToElement(canonical.Length == 0 ? [] : canonical.Split(',')),
    };

    /// <summary>JSON 型別不對回 null，其餘交給 <see cref="PolicyDefinition.Normalize"/>（<paramref name="options"/> 來自 <see cref="PolicyOptionSource"/>）。</summary>
    public static string? FromJson(PolicyDefinition def, JsonElement value, IReadOnlyList<string>? options)
    {
        string? raw = def.Kind switch
        {
            PolicyKind.Integer => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)
                ? n.ToString(CultureInfo.InvariantCulture) : null,
            PolicyKind.Boolean => value.ValueKind switch { JsonValueKind.True => "true", JsonValueKind.False => "false", _ => null },
            PolicyKind.Choice => value.ValueKind == JsonValueKind.String ? value.GetString() : null,
            PolicyKind.UtcOffset => value.ValueKind == JsonValueKind.String ? value.GetString() : null,
            _ => value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String)
                ? string.Join(",", value.EnumerateArray().Select(e => e.GetString())) : null,
        };
        return def.Normalize(raw, options);
    }

    /// <summary>CodeList 的值裡落在寫死黑名單的項目（正規化後）；沒有黑名單或型別不對回空清單。</summary>
    public static IReadOnlyList<string> ForbiddenItems(PolicyDefinition def, JsonElement value) =>
        def.Forbidden is null || value.ValueKind != JsonValueKind.Array || !value.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String)
            ? []
            : def.ForbiddenIn(string.Join(",", value.EnumerateArray().Select(e => e.GetString())));

    public static bool HasRange(PolicyDefinition def) => def.Kind is PolicyKind.Integer or PolicyKind.CodeList or PolicyKind.Recipients or PolicyKind.HostList;

    public static bool HasOptions(PolicyDefinition def) => def.Kind is PolicyKind.Choice or PolicyKind.RoleSet or PolicyKind.UtcOffset or PolicyKind.CodeSet;

    public static SystemPolicyResponse System(PolicyDefinition def, PolicyResolution r, IReadOnlyList<string>? options) => new(
        def.Code, def.Category, def.Kind, def.Scope, def.Unit,
        HasRange(def) ? def.Min : null, HasRange(def) ? def.Max : null, HasOptions(def) ? options : null,
        ToJson(def, r.Factory), r.System is null ? null : ToJson(def, r.System), ToJson(def, r.System ?? r.Factory), def.DynamicRecipients,
        def.GroupsOnly ? true : null, def.Kind == PolicyKind.CodeSet ? def.Required ?? [] : null);

    public static ModulePolicyResponse Module(PolicyDefinition def, PolicyResolution r, IReadOnlyList<string>? options) => new(
        def.Code, def.Category, def.Kind, def.Unit,
        HasRange(def) ? def.Min : null, HasRange(def) ? def.Max : null, HasOptions(def) ? options : null,
        ToJson(def, r.System ?? r.Factory), r.Override is null ? null : ToJson(def, r.Override), ToJson(def, r.Effective));
}
