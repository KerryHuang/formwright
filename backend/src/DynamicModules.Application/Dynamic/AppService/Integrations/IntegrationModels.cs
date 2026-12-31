using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>整合的狀態（設計 §5.1）。只由當下條件推導，Dynamic_AppIntegration.Status 只是上一次調和的結果。</summary>
public static class IntegrationStatus
{
    public const string Disabled = "Disabled", Waiting = "Waiting", Active = "Active", Suspended = "Suspended", Held = "Held", Blocked = "Blocked";
}

/// <summary>由條件推導的目標，尚未考慮完整性檢查與安裝是否成功。</summary>
public enum IntegrationTarget { Disabled, Waiting, Install, Run, Suspended, Held }

public static class IntegrationState
{
    /// <summary>設計 §5.1 的狀態表。<paramref name="holdOnPartnerClosed"/> 為 true 代表 onPartnerClosed = block。</summary>
    public static IntegrationTarget Derive(bool enabled, bool installed, bool ownerOpen, bool partnersPresent, bool holdOnPartnerClosed)
    {
        if (!enabled) return IntegrationTarget.Disabled;
        if (!installed) return ownerOpen && partnersPresent ? IntegrationTarget.Install : IntegrationTarget.Waiting;
        if (!ownerOpen) return IntegrationTarget.Suspended;
        if (partnersPresent) return IntegrationTarget.Run;
        return holdOnPartnerClosed ? IntegrationTarget.Held : IntegrationTarget.Suspended;
    }
}

/// <summary>整合建立並登記的東西（Dynamic_AppIntegration.ItemsJson）。</summary>
/// <remarks>Conversions 是整合建立的轉換代碼（pb1 D-14）；格式 13 之前存的 ItemsJson 沒有這個鍵，讀成空的。</remarks>
public sealed record IntegrationItems(List<IntegrationFieldItem>? Fields, List<string>? Events, List<string>? Checks, List<string>? Conversions = null)
{
    public List<IntegrationFieldItem> Fields { get; init; } = Fields ?? [];
    public List<string> Events { get; init; } = Events ?? [];
    public List<string> Checks { get; init; } = Checks ?? [];
    public List<string> Conversions { get; init; } = Conversions ?? [];

    /// <summary>整合宣告的履約來源（target 符號，s2e §4.4）；格式 15 之前存的 ItemsJson 沒有這個鍵，讀成空的。</summary>
    public List<string> TraceTotals { get; init; } = [];

    /// <summary>
    /// 整合建立（或認領）的轉換代碼 → 轉換 id（#179 審查必修 1），比照 <see cref="IntegrationFieldItem.FieldId"/>：
    /// 刪除擁有者時以 id 認所有權，客戶刪掉整合轉換後用同一個代號自建的不會被當成整合的。沒有這個鍵的舊資料一律不認（照一般轉換擋）。
    /// </summary>
    public Dictionary<string, long> ConversionIds { get; init; } = [];

    /// <summary>整合自己停用（Suspended、Disabled）當下原本啟用的事件、檢查與轉換；恢復時只還原這些，客戶自己停用的不被打開（設計 §4、pb1 D-14）。</summary>
    public IntegrationSuspendedItems? SuspendedActive { get; init; }

    /// <summary>
    /// 安裝或調和時因夥伴流程沒有而從事件 fromStates 略過的狀態（事件代碼 → 選項 id，複審 N2）。只有現值正好是「宣告扣掉這些」才不算客戶改過；
    /// 沒有這個鍵的舊資料讀成空的（現值比宣告少就算衝突）。
    /// </summary>
    public Dictionary<string, List<long>> SkippedFromStates { get; init; } = [];

    /// <summary>
    /// 整合寫進事件的變更通知群組（事件代碼 → 群組 id，v4 #385）。升級靠它分辨現值是客戶改的還是當初裝的：之後調整積木包的群組對應，
    /// 宣告的代號會解析成別的群組，不能拿現在的對應回推。沒有這個鍵的舊資料，現值等於宣告時由下一次調和補記。
    /// </summary>
    public Dictionary<string, List<long>> NotifyGroups { get; init; } = [];

    /// <summary>
    /// 升級時引用的欄位換了登記的整合，但還沒接過去的部分（#574）；沒有就是 null。重試、啟用、重新開啟時由調和先接完才算安裝完整，
    /// 光看現在的設定分不出是客戶改的還是沒換到。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PendingRewire? Rewire { get; init; }

    public static IntegrationItems Empty => new([], [], []);

    /// <summary>
    /// 讀登記的唯一入口（#578）：語法壞掉、空字串、整份是 null、清單裡有 null 都回 null，呼叫端決定略過並提示或明確拒絕，不會丟例外。
    /// 登記一律由 <see cref="ToJson"/> 寫入、沒有東西時是 <c>{}</c>，空字串不是合法的登記。
    /// </summary>
    public static IntegrationItems? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<IntegrationItems>(json, Options) is { } items && items.Complete ? items : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>每個清單都在、裡面沒有 null；少了的鍵由屬性補成空的，明寫 null 才會不完整。</summary>
    private bool Complete =>
        Fields.All(f => f is { Module: not null, Code: not null }) && Events.All(x => x is not null) && Checks.All(x => x is not null)
        && Conversions.All(x => x is not null) && TraceTotals?.All(x => x is not null) == true && ConversionIds is not null
        && SkippedFromStates?.Values.All(x => x is not null) == true && NotifyGroups?.Values.All(x => x is not null) == true
        && (SuspendedActive is null || SuspendedActive.Events.Concat(SuspendedActive.Checks).Concat(SuspendedActive.Conversions).All(x => x is not null))
        && (Rewire is null || (Rewire.Fields.Values.All(x => x is not null) && Rewire.Events.Values.All(x => x is not null)));

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

public sealed record IntegrationSuspendedItems(List<string>? Events, List<string>? Checks, List<string>? Conversions = null)
{
    public List<string> Events { get; init; } = Events ?? [];
    public List<string> Checks { get; init; } = Checks ?? [];
    public List<string> Conversions { get; init; } = Conversions ?? [];
}

/// <summary>待改接的項目換之前解析出來的樣子：欄位（<c>模組.代號</c>）→ 設定、事件代碼 → 定義。</summary>
public sealed record PendingRewire(Dictionary<string, FieldConfig>? Fields, Dictionary<string, EventInput>? Events)
{
    public Dictionary<string, FieldConfig> Fields { get; init; } = Fields ?? [];
    public Dictionary<string, EventInput> Events { get; init; } = Events ?? [];
}

public sealed record IntegrationFieldItem(string Module, string Code, long FieldId);

public static class IntegrationDeclarations
{
    /// <summary>讀宣告的唯一入口（#578）：沒有宣告是空清單；語法壞掉、整份是 null、清單裡有 null 都回 null，不會丟例外。</summary>
    public static List<AppIntegrationDecl>? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<AppIntegrationDecl>>(json, AppJson.StrictOptions) is { } decls && decls.All(Complete) ? decls : null; }
        catch (JsonException) { return null; }
    }

    private static bool Complete(AppIntegrationDecl? d) =>
        d is { Code: not null, Name: not null } && d.With.All(w => w?.Id is not null) && d.Fields.All(f => f is { Module: not null, Code: not null })
        && d.Events.All(e => e is { Code: not null, Source: not null, Trigger: not null } && e.Effects.All(x => x is not null)) && d.Checks.All(c => c?.Code is not null)
        && (d.Conversions ?? []).All(c => c?.Code is not null) && (d.TraceTotals ?? []).All(t => t is { Target: not null, Module: not null });

    public static string ToJson(IEnumerable<AppIntegrationDecl> decls) => JsonSerializer.Serialize(decls, AppJson.StrictOptions);

    /// <summary>宣告讀不出來（JSON 損壞）時 Corrupt 為 true、Decl 為 null。</summary>
    public static (AppIntegrationDecl? Decl, bool Corrupt) TryFind(App app, string code) =>
        TryParse(app.IntegrationsJson) is { } decls ? (decls.FirstOrDefault(d => d.Code == code), false) : (null, true);

    /// <summary>
    /// 整合的宣告或登記讀不出來時回原因的訊息鍵，都讀得出來回 null（#578）。宣告裡找不到這個整合也算：
    /// 升級只換或加宣告、不會拿掉，正常的資料一定找得到。
    /// </summary>
    public static string? Damage(App owner, AppIntegration row) =>
        TryFind(owner, row.Code).Decl is null ? MessageText.IntegrationDeclarationUnreadable
        : IntegrationItems.TryParse(row.ItemsJson) is null ? MessageText.IntegrationItemsUnreadable
        : null;

    /// <summary>整合讀不出來而明確拒絕操作時的訊息（409）。</summary>
    public static MessageRef Unreadable(App owner, AppIntegration row) => MessageRef.Of(MessageText.IntegrationUnreadable, owner.NameI18n, row.Code);
}
