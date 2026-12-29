using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 事件事實鎖（設計 §4.7）：一筆來源記錄只要產生過事實就是「已記帳」，除狀態欄位與入帳後仍可補的註記欄位（fl1 F-01）外不能修改、不能刪除。
/// 一律查事實表，不看模組現在有沒有事件定義：鎖的是資料（這筆已經產生連動記錄），不是定義。
/// 列層級例外（s2e §4.13）：請求可以帶明細，但只能是對既有列的履約欄位人工輸入；其他欄位沒送或與保存值相同。
/// </summary>
public class EventFactLock(IEventFactRepository facts, IModuleRepository modules, IRecordRepository records)
{
    public static MessageRef EditMessage => MessageRef.Of(MessageText.BookedEditLocked);
    public const string DeleteMessage = "這筆記錄已經產生連動記錄（已記帳），不能刪除；要作廢請轉移到作廢狀態";

    /// <summary>已記帳：有鎖來源的事實（s4p3 K-10：佔用效果寫 locksSource: false 的事實不算）。修改、重算、附件、明細手選都看這個。</summary>
    public Task<bool> IsFrozenAsync(long recordId, CancellationToken ct) => facts.AnyLockingBySourceAsync(recordId, ct);

    /// <summary>刪除守衛：任何事實都算（K-10：不鎖來源的佔用事實也擋刪除，否則佔用帳會指到不存在的記錄）。</summary>
    public Task<bool> HasFactsAsync(long recordId, CancellationToken ct) => facts.AnyBySourceAsync(recordId, ct);

    /// <summary>
    /// 已記帳時仍可寫的註記欄位鍵（fl1 D-10）：表頭模組啟用中、標了 <see cref="Domain.ValueObjects.FieldConfig.EditableAfterBooking"/> 的欄位。
    /// 入口（<see cref="RejectEdit"/>、存檔的 frozenWritable）、後盾（<see cref="FactBackstopStage"/>）、期間鎖定的豁免共用這一份。
    /// 明細模組一律空集合（第一版只收表頭，§1.3）；計算欄位、狀態欄位、履約欄位就算標了也不算（資格守衛之外再擋一次）。
    /// </summary>
    public static IReadOnlySet<string> AnnotationKeysOf(Module module)
    {
        if (Domain.Modules.ModuleRelations.IsDetail(module)) return new HashSet<string>();
        return module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Status == FieldStatus.Active && f.Config.EditableAfterBooking && f.Id != module.Workflow?.StatusFieldId
                && f.Type is not (FieldType.Formula or FieldType.Rollup or FieldType.AutoNumber or FieldType.Attachment) && f.Config.TraceTotal is null)
            .Select(f => f.Key).ToHashSet();
    }

    /// <summary>
    /// 已記帳的記錄，請求若碰到狀態欄位與註記欄位（<see cref="AnnotationKeysOf"/>）以外的值就回 409；否則 null。明細只看有沒有帶（刪除流程等沒有明細內容的呼叫端用）。
    /// <paramref name="withStatus"/>：隨這次狀態變更才必填的表頭欄位（例：取消原因），視同狀態變更的一部分，見 <see cref="RequiredByStatusChange"/>。
    /// </summary>
    public ServiceResult? RejectEdit(Module module, IEnumerable<string> touchedKeys, bool touchesDetails, IReadOnlySet<string>? withStatus = null)
    {
        var status = module.Workflow?.StatusFieldKey;
        var annotations = AnnotationKeysOf(module);
        return touchesDetails || touchedKeys.Any(k => k != status && withStatus?.Contains(k) != true && !annotations.Contains(k))
            ? ServiceResult.Conflict(EditMessage) : null;
    }

    /// <summary>
    /// 只因這次狀態變更才必填、且保存值為空的表頭欄位：以保存值加上新狀態求值的必填集合，減去保存值本身的必填集合，再只留保存值為空的
    /// （s2e §4.13，主控裁決：已有值的欄位一律照擋）。只換狀態、不採用請求裡其他欄位的值，所以放行範圍只由狀態決定
    /// （例：已記帳的單據改成取消時才必填的取消原因）。前端表單以同一份「保存值＋新狀態」投影判斷。
    /// </summary>
    public static IReadOnlySet<string> RequiredByStatusChange(
        Module module, IReadOnlyDictionary<string, JsonElement?> stored, IReadOnlyDictionary<string, JsonElement?> request,
        Domain.FieldTypes.FieldTypeRegistry registry, IReadOnlySet<string> userIds, DateOnly today)
    {
        if (module.Workflow?.StatusFieldKey is not { } status || !request.TryGetValue(status, out var next)) return new HashSet<string>();
        var after = new Dictionary<string, JsonElement?>(stored) { [status] = next };
        var before = Domain.Rules.RuleEngine.Evaluate(module, stored, stored, registry, userIds, today).RequiredFieldIds;
        var now = Domain.Rules.RuleEngine.Evaluate(module, after, stored, registry, userIds, today).RequiredFieldIds;
        var ids = now.Where(id => !before.Contains(id)).ToHashSet();
        return module.Blocks.SelectMany(b => b.Fields).Where(f => ids.Contains(f.Id) && IsEmpty(stored.GetValueOrDefault(f.Key)))
            .Select(f => f.Key).ToHashSet();
    }

    /// <summary>空值：沒有、null、空字串、空陣列。</summary>
    private static bool IsEmpty(JsonElement? v) => v is null
        || v.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
        || v.Value.ValueKind == JsonValueKind.String && v.Value.GetString() == ""
        || v.Value.ValueKind == JsonValueKind.Array && v.Value.GetArrayLength() == 0;

    /// <summary>
    /// 已記帳的記錄：表頭只能有狀態欄位；明細只放行「既有列、不刪除、履約欄位以外沒送或與保存值相同」（s2e §4.13）。違反回 409；否則 null。
    /// 能不能手記、上下限由 TraceTotalStage 照舊判斷。
    /// </summary>
    public async Task<ServiceResult?> RejectEditAsync(
        Module module, long recordId, IEnumerable<string> touchedKeys, Dictionary<string, List<DetailRowInput>>? details, CancellationToken ct,
        IReadOnlySet<string>? withStatus = null)
    {
        if (RejectEdit(module, touchedKeys, false, withStatus) is { } header) return header;
        return await RejectRowsAsync(details, ct);
    }

    /// <summary>明細與巢狀子表（s2g5 審查 R3）逐層套同一條列層級例外：只能是既有列、不刪除、履約欄位以外沒送或與保存值相同。</summary>
    private async Task<ServiceResult?> RejectRowsAsync(IReadOnlyDictionary<string, List<DetailRowInput>>? details, CancellationToken ct)
    {
        foreach (var (childKey, rows) in details ?? new Dictionary<string, List<DetailRowInput>>())
        {
            if (rows is not { Count: > 0 }) continue;
            var child = await modules.GetByKeyAsync(childKey, includeChildren: true, ct);
            if (child is null) return ServiceResult.Conflict(EditMessage);
            var fields = child.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Key);
            foreach (var row in rows)
            {
                if (row.Id is not { } id || row.Delete) return ServiceResult.Conflict(EditMessage);
                var saved = await records.GetAsync(id, ct);
                if (saved is null || saved.ModuleId != child.Id) return ServiceResult.Conflict(EditMessage);
                var stored = RecordValueProcessor.Parse(saved.ValuesJson);
                foreach (var (key, value) in row.Values ?? [])
                {
                    if (fields.TryGetValue(key, out var f) && f.Config.TraceTotal is not null) continue;
                    if (!Same(value, stored.GetValueOrDefault(key))) return ServiceResult.Conflict(EditMessage);
                }
                if (await RejectRowsAsync(row.Details, ct) is { } nested) return nested;
            }
        }
        return null;
    }

    /// <summary>
    /// 請求實際改到的表頭鍵：本模組啟用中、不是計算或系統欄位（公式、彙總、自動編號、附件、履約），且與保存值不同（<see cref="Same"/>：數字比數值、空與沒有相同）。
    /// 期間鎖定入口的註記豁免與修改的「純補註記」「混改」判斷共用這一份（fl1 第三次複審 R4）；呼叫端先濾掉使用者不能寫的輸入（P1-01）。
    /// </summary>
    public static List<string> ChangedKeys(Module module, IReadOnlyDictionary<string, JsonElement?> requested, IReadOnlyDictionary<string, JsonElement?> saved)
    {
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active
                && f.Type is not (FieldType.Formula or FieldType.Rollup or FieldType.AutoNumber or FieldType.Attachment) && f.Config.TraceTotal is null)
            .Select(f => f.Key).ToHashSet();
        return requested.Where(kv => fields.Contains(kv.Key) && !Same(kv.Value, saved.GetValueOrDefault(kv.Key)))
            .Select(kv => kv.Key).ToList();
    }

    /// <summary>與保存值相同：數字比數值（同位數，10 與 10.000 相同），空與沒有相同，字串比內容，陣列見 <see cref="SameArray"/>，其他比原始文字。</summary>
    internal static bool Same(JsonElement? a, JsonElement? b)
    {
        bool Empty(JsonElement? x) => x is null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } || x is { ValueKind: JsonValueKind.String } s && s.GetString() == "";
        if (Empty(a) || Empty(b)) return Empty(a) && Empty(b);
        if (a!.Value.ValueKind == JsonValueKind.Number && b!.Value.ValueKind == JsonValueKind.Number
            && a.Value.TryGetDecimal(out var x) && b.Value.TryGetDecimal(out var y)) return x == y;
        if (a.Value.ValueKind == JsonValueKind.String && b!.Value.ValueKind == JsonValueKind.Number
            && decimal.TryParse(a.Value.GetString(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var sx)
            && b.Value.TryGetDecimal(out var sy)) return sx == sy;
        // 字串比內容：保存的 JSON 會跳脫非 ASCII 與 HTML 敏感字元（急、&），請求原文不跳脫，不能比原文
        if (a.Value.ValueKind == JsonValueKind.String && b!.Value.ValueKind == JsonValueKind.String) return a.Value.GetString() == b.Value.GetString();
        if (a.Value.ValueKind == JsonValueKind.Array && b!.Value.ValueKind == JsonValueKind.Array) return SameArray(a.Value, b.Value);
        return a.Value.GetRawText() == b!.Value.GetRawText();
    }

    /// <summary>
    /// 陣列依內容比、不比原文（#561）。全是字串的（多選）不看順序與重複：保存端依選項順序排序、去重，請求端照送出的順序。
    /// 其他（附件的物件陣列）順序有意義，逐一比內容，物件的屬性順序不影響。
    /// </summary>
    internal static bool SameArray(JsonElement a, JsonElement b)
    {
        static bool Strings(JsonElement x) => x.EnumerateArray().All(i => i.ValueKind == JsonValueKind.String);
        if (Strings(a) && Strings(b))
            return a.EnumerateArray().Select(i => i.GetString()).ToHashSet(StringComparer.Ordinal).SetEquals(b.EnumerateArray().Select(i => i.GetString()));
        return JsonNode.DeepEquals(JsonNode.Parse(a.GetRawText()), JsonNode.Parse(b.GetRawText()));
    }
}
