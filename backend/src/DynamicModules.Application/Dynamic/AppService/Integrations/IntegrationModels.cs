using System.Text.Json;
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
    /// 客戶自己改過通知群組的事件（代碼 → 他指定的群組，#586）；空清單是客戶決定不通知任何人。只有「調整通知群組」會加上或拿掉；刪群組只從清單扣掉那個群組。
    /// 有標記的一律保留客戶的，新版改了通知對象時當成兩邊都改過；事件不見了，補建時照這裡還原。只會是登記過的事件，沒有這個鍵的舊資料讀成空的。
    /// </summary>
    public Dictionary<string, List<long>> NotifyEdited { get; init; } = [];

    /// <summary>
    /// 升級時引用的欄位換了登記的整合，但還沒接過去的部分（#574）；沒有就是 null。重試、啟用、重新開啟時由調和先接完才算安裝完整，
    /// 光看現在的設定分不出是客戶改的還是沒換到。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PendingRewire? Rewire { get; init; }

    public static IntegrationItems Empty => new([], [], []);

    /// <summary>登記是 <c>{}</c>：這個整合還沒寫過登記（沒有安裝過）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Unwritten { get; private init; }

    /// <summary>
    /// 解析並驗登記（#578）：不完整就回 null、不丟例外，呼叫端決定略過並提示或明確拒絕。在缺的清單補成空的之前先看原始內容：
    /// <c>{}</c> 是還沒寫過；寫過的一定有 fields、events、checks（<see cref="ToJson"/> 一律寫出），後來的格式才有的鍵可以沒有，明寫 null 一律是損壞。
    /// 內容也要說得通：代號非空、不重複，id 是正數，轉換的 id 對照只列登記過的轉換。
    /// </summary>
    public static IntegrationItems? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var raw = JsonDocument.Parse(json);
            if (raw.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!raw.RootElement.EnumerateObject().Any()) return Empty with { Unwritten = true };
            return Written(raw.RootElement) && raw.RootElement.Deserialize<IntegrationItems>(Options) is { } items && items.Sound ? items : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>原始 JSON 的必要鍵都在、該是清單的沒有明寫 null（suspendedActive 沒有暫停過就是 null）。</summary>
    private static bool Written(JsonElement root)
    {
        static bool NoNulls(JsonElement o, string? allowed = null) => o.EnumerateObject().All(p => p.Value.ValueKind != JsonValueKind.Null || p.Name == allowed);
        static bool Has(JsonElement o, params string[] keys) => keys.All(k => o.TryGetProperty(k, out _));
        return Has(root, "fields", "events", "checks") && NoNulls(root, "suspendedActive")
            && (!root.TryGetProperty("suspendedActive", out var paused) || paused.ValueKind != JsonValueKind.Object || NoNulls(paused) && Has(paused, "events", "checks"))
            && (!root.TryGetProperty("rewire", out var rewire) || rewire.ValueKind != JsonValueKind.Object || NoNulls(rewire));
    }

    private bool Sound
    {
        get
        {
            static bool Codes(IReadOnlyCollection<string> list) => list.All(x => !string.IsNullOrWhiteSpace(x)) && list.Distinct(StringComparer.Ordinal).Count() == list.Count;
            static bool Ids(Dictionary<string, List<long>> map) => map.All(x => x.Key.Length > 0 && x.Value is not null && x.Value.All(id => id > 0));
            return Fields.All(f => f is { FieldId: > 0 } && !string.IsNullOrWhiteSpace(f.Module) && !string.IsNullOrWhiteSpace(f.Code))
                && Fields.DistinctBy(f => (f.Module, f.Code)).Count() == Fields.Count && Fields.DistinctBy(f => f.FieldId).Count() == Fields.Count
                && Codes(Events) && Codes(Checks) && Codes(Conversions) && TraceTotals.All(x => !string.IsNullOrWhiteSpace(x))
                && ConversionIds.All(x => x.Value > 0 && Conversions.Contains(x.Key)) && ConversionIds.Values.Distinct().Count() == ConversionIds.Count
                && Ids(SkippedFromStates) && Ids(NotifyGroups) && Ids(NotifyEdited) && NotifyEdited.Keys.All(Events.Contains)
                && (SuspendedActive is null || Codes(SuspendedActive.Events) && Codes(SuspendedActive.Checks) && Codes(SuspendedActive.Conversions))
                && (Rewire is null || Rewire.Fields.Values.All(x => x is not null) && Rewire.Events.Values.All(x => x is { Key: not null, Definition: not null }));
        }
    }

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

/// <summary>逐個整合讀回的結果：可信的宣告，與不可信的那幾個（沒有就是 null；整份都讀不懂時是空清單）。</summary>
public sealed record StoredDeclarations(List<AppIntegrationDecl> Decls, List<DamagedDeclaration>? Damaged);

/// <summary>不可信的宣告原文；<see cref="Code"/> 是它寫的整合代號，連代號都讀不出來是 null。</summary>
public sealed record DamagedDeclaration(string? Code, JsonElement Raw);

public static class IntegrationDeclarations
{
    /// <summary>整份解析並驗宣告（#578）：沒有宣告是空清單；有任何一個整合不可信就回 null、不丟例外。</summary>
    public static List<AppIntegrationDecl>? TryParse(string? json) => Read(json) is { Damaged: null } read ? read.Decls : null;

    /// <summary>
    /// 逐個整合解析並驗：一個壞了只有它不可信，其他照常可用。宣告一律由 <see cref="ToJson"/> 寫入、不寫 null，
    /// 所以明寫 null 一律是損壞（在缺的清單補成空的之前判斷）；內容用匯入積木包的同一份規則驗（<see cref="AppPackageValidator.DeclarationError"/>）。
    /// </summary>
    public static StoredDeclarations Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new([], null);
        List<JsonElement> raw;
        try
        {
            if (JsonSerializer.Deserialize<JsonElement>(json) is not { ValueKind: JsonValueKind.Array } root) return new([], []);
            raw = [.. root.EnumerateArray()];
        }
        catch (JsonException) { return new([], []); }
        static string? CodeOf(JsonElement e) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var twice = raw.Select(CodeOf).GroupBy(c => c, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var read = raw.Select(e => (Raw: e, Code: CodeOf(e), Decl: CodeOf(e) is { } code && !twice.Contains(code) ? One(e) : null)).ToList();
        var damaged = read.Where(x => x.Decl is null).Select(x => new DamagedDeclaration(x.Code, x.Raw)).ToList();
        return new([.. read.Where(x => x.Decl is not null).Select(x => x.Decl!)], damaged.Count > 0 ? damaged : null);
    }

    private static AppIntegrationDecl? One(JsonElement raw)
    {
        try
        {
            if (raw.Deserialize<AppIntegrationDecl>(AppJson.StrictOptions) is not { } decl) return null;
            if (decl.PlanOutputs is not null) decl = decl with { PlanOutputs = PlanService.PlanDeclarations.Stored(decl.PlanOutputs) };
            return !DropsNull($"[{raw.GetRawText()}]", ToJson([decl])) && AppPackageValidator.DeclarationError(decl) is null ? decl : null;
        }
        // 規則函式不該丟例外（IntegrationRegistryMutationTests 直接打它把關）；這裡是最後一道：讀不懂的內容一律當成不可信，不讓一筆壞資料變成 500
        catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException or FormatException or ArgumentException or NullReferenceException) { return null; }
    }

    /// <summary>原始內容有明寫的 null，解析再寫出時不見了。條件、欄位設定這類照原樣保存的內容裡的 null 會留著，不算。</summary>
    private static bool DropsNull(string json, string written)
    {
        using var before = JsonDocument.Parse(json);
        using var after = JsonDocument.Parse(written);
        return Lost(before.RootElement, after.RootElement);

        static bool Lost(JsonElement a, JsonElement b) => (a.ValueKind, b.ValueKind) switch
        {
            (JsonValueKind.Object, JsonValueKind.Object) => a.EnumerateObject().Any(p =>
                b.TryGetProperty(p.Name, out var kept) ? Lost(p.Value, kept) : p.Value.ValueKind == JsonValueKind.Null),
            (JsonValueKind.Array, JsonValueKind.Array) => a.EnumerateArray().Zip(b.EnumerateArray()).Any(x => Lost(x.First, x.Second)),
            (JsonValueKind.Null, var kind) => kind != JsonValueKind.Null,
            _ => false
        };
    }

    public static string ToJson(IEnumerable<AppIntegrationDecl> decls) => JsonSerializer.Serialize(decls, AppJson.StrictOptions);
}
