using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>帶入使用者部門的欄位與它的依據（同模組使用者欄位），兩者都要啟用中。</summary>
internal static class FromUserFields
{
    public static IEnumerable<(Field Field, Field Basis, FromUserConfig Config)> Of(Module module)
    {
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        foreach (var f in fields)
            if (f is { Type: FieldType.Reference, Config.FromUser: { } from }
                && fields.FirstOrDefault(x => x.Id == from.FieldId && x.Type == FieldType.User) is { } basis)
                yield return (f, basis, from);
    }

    /// <summary>有宣告 fromUser 的欄位鍵（表頭模組才有效）：查表帶值不寫這些欄位，由 fromUser 決定。</summary>
    public static IReadOnlySet<string> TargetKeys(Module module) =>
        ModuleRelations.IsDetail(module) ? new HashSet<string>() : Of(module).Select(x => x.Field.Key).ToHashSet();

    /// <summary>有查表帶值的條件用到 fromUser 欄位：fromUser 帶出部門後要再跑一次查表。</summary>
    public static bool FeedsLookup(Module module)
    {
        var targets = Of(module).Select(x => x.Field.Id).ToHashSet();
        return targets.Count > 0 && module.Blocks.SelectMany(b => b.Fields)
            .Any(f => f.Status == FieldStatus.Active && f.Config.Lookup?.ValueFieldId is not null && f.Config.Lookup.OwnFieldIds().Any(targets.Contains));
    }

    /// <summary>
    /// fromUser 帶出部門後補跑查表的起點（HRM 設計 §7.4 第 17 條）：第一次查表前的輸入，加上 fromUser 寫入的鍵，第一次查表的結果全部丟掉。
    /// 之後照常跑一趟查表，結果就和使用者在原始請求裡直接填了這個部門一樣；手填值與帶值鏈的結果都在快照裡。
    /// </summary>
    public static void ResetForRefill(
        Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?> beforeLookup, IReadOnlySet<string> fromUserKeys)
    {
        var written = fromUserKeys.Where(input.ContainsKey).ToDictionary(key => key, key => input[key]);
        input.Clear();
        foreach (var (key, value) in beforeLookup) input[key] = value;
        foreach (var (key, value) in written) input[key] = value;
    }

    public static string? UserOf(IReadOnlyDictionary<string, JsonElement?> values, Field basis) =>
        values.TryGetValue(basis.Key, out var v) && v is { ValueKind: JsonValueKind.String } s && s.GetString() is { Length: > 0 } id ? id : null;

    public static string? KeyOf(IReadOnlyDictionary<string, JsonElement?> values, Field field) =>
        values.TryGetValue(field.Key, out var v) && v is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } e ? ReferenceHandler.KeyOf(e) : null;

    public static JsonElement? ValueOf(long? departmentId) =>
        departmentId is { } id ? JsonSerializer.SerializeToElement(id.ToString(CultureInfo.InvariantCulture)) : null;
}

/// <summary>寫入步驟的結果：系統填入的欄位鍵、加上帶出部門後的合法參照鍵、手改跟隨欄位的錯誤（鍵是欄位 key）。</summary>
public sealed record FromUserResult(
    IReadOnlySet<string> SystemKeys, IReadOnlyDictionary<long, IReadOnlySet<string>> ValidRefKeys, Dictionary<string, string[]> Errors);

/// <summary>
/// 帶入使用者的部門（HRM 設計 §7.2，H-05）的寫入步驟，在帶值鏈與查表帶值之後（審查 r2 P2：讀這次實際會保存的依據值）：
/// <list type="bullet">
/// <item>follow：依據欄位有值時，本欄位＝那個人現在的核心部門（沒有部門就是空白），一律由系統寫入；使用者送了和保存值、應有值都不同的值回 400（唯讀）。
/// 依據欄位空白時本欄位照一般參照手填。</item>
/// <item>snapshot：只在新增、依據欄位有值、本欄位沒填時帶入當時的部門；之後可改，不跟著調動。</item>
/// </list>
/// 依據值＝這次輸入（已去掉無權寫入的鍵、含帶值鏈與查表帶值）；沒送時新增取依據欄位的預設值（凍結欄位不套預設），修改取保存值，
/// 和 <see cref="RecordValueProcessor.Process"/> 的取值一致。查表帶值不寫 fromUser 欄位（<see cref="FromUserFields.TargetKeys"/>），之後沒有步驟會覆寫它。
/// 帶出的部門以系統身分寫入（停用的部門也照寫，那是那個人現在的部門），不看呼叫端對部門欄位的權限。
/// </summary>
public sealed class FromUserFill(IOrganizationRepository org, IMessageCatalog messages, RequestLocale locale)
{
    public async Task<FromUserResult> ApplyAsync(
        Module module, Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlyDictionary<long, IReadOnlySet<string>> validRefKeys, IReadOnlyDictionary<long, FieldLock> frozen, ErrorReader reader, CancellationToken ct)
    {
        var systemKeys = new HashSet<string>();
        var errors = new Dictionary<string, string[]>();
        var targets = FromUserFields.Of(module).ToList();
        if (targets.Count == 0 || ModuleRelations.IsDetail(module)) return new FromUserResult(systemKeys, validRefKeys, errors);

        Dictionary<string, long>? departments = null;
        var valid = new Dictionary<long, IReadOnlySet<string>>(validRefKeys);
        foreach (var (field, basis, config) in targets)
        {
            var merged = new Dictionary<string, JsonElement?>(previous ?? new Dictionary<string, JsonElement?>());
            if (input.TryGetValue(basis.Key, out var typedUser)) merged[basis.Key] = typedUser;
            // 表頭的使用者欄位只有固定預設值（DefaultToday、表頭預設不適用）
            else if (previous is null && !frozen.ContainsKey(basis.Id) && basis.Config.DefaultValue is { } dflt) merged[basis.Key] = dflt;
            if (FromUserFields.UserOf(merged, basis) is not { } userId) continue;
            if (!config.IsFollow)
            {
                if (previous is not null || FromUserFields.KeyOf(input, field) is not null) continue;
            }
            departments ??= await org.ListUserDepartmentsAsync(ct);
            long? department = departments.TryGetValue(userId, out var d) ? d : null;
            var expected = department?.ToString(CultureInfo.InvariantCulture);
            if (config.IsFollow && input.ContainsKey(field.Key))
            {
                var typed = FromUserFields.KeyOf(input, field);
                var saved = previous is null ? null : FromUserFields.KeyOf(previous, field);
                if (typed != expected && (previous is null ? typed is not null : typed != saved))
                {
                    if (!await reader.SeesAsync(field, ct) || !await reader.SeesAsync(basis, ct))
                        errors.TryAdd(RecordValueProcessor.RecordErrorKey, [messages.Get(locale.Current, MessageText.RefParentMismatchHidden)]);
                    else errors[field.Key] = [messages.Get(locale.Current, MessageText.FromUserReadOnly, field.LabelI18n.Resolve(locale.Current), basis.LabelI18n.Resolve(locale.Current))];
                    continue;
                }
            }
            input[field.Key] = FromUserFields.ValueOf(department);
            systemKeys.Add(field.Key);
            if (expected is not null) valid[field.Id] = new HashSet<string> { expected };
        }
        return new FromUserResult(systemKeys, valid, errors);
    }
}

/// <summary>
/// 組織異動時更新 follow 欄位（HRM 設計 §7.2，主控決定 T-03）：與異動同一個交易，只寫未刪除、所在模組不是 Closed 的表頭記錄；
/// 靜默寫入（不觸發事件、不受期間鎖與簽核鎖的後盾擋），歷程記來由「依組織異動更新」（<see cref="HistoryCauses.OrgSync"/>）。
/// 應用程式重新開啟時以 <paramref name="userIds"/> 為 null 整批調和。
/// </summary>
public sealed class FromUserSync(
    IOrganizationRepository org, IModuleRepository modules, IRecordRepository records, FieldTypeRegistry registry,
    IWriteJournal journal, RecordHistoryWriter history, HistoryCause cause, IOperationContext operation)
{
    /// <param name="userIds">只更新依據欄位是這些人的記錄；null 表示全部。</param>
    /// <param name="moduleIds">只看這些模組；null 表示全部。</param>
    /// <returns>更新的記錄筆數。</returns>
    public async Task<int> SyncAsync(IReadOnlyCollection<string>? userIds, IReadOnlyCollection<long>? moduleIds, CancellationToken ct)
    {
        var all = await modules.ListWithFieldsAsync(ct);
        var targets = all.Where(m => m.Status != ModuleStatus.Closed && !ModuleRelations.IsDetail(m)
                && (moduleIds is null || moduleIds.Contains(m.Id)))
            .Select(m => (Module: m, Fields: FromUserFields.Of(m).Where(x => x.Config.IsFollow).ToList()))
            .Where(x => x.Fields.Count > 0).ToList();
        if (targets.Count == 0) return 0;

        var departments = await org.ListUserDepartmentsAsync(ct);
        var users = userIds?.ToHashSet(StringComparer.Ordinal);
        var updated = 0;
        using var _ = cause.Enter(new HistoryCauseInfo(HistoryCauses.OrgSync, operation.OperationId, null));
        foreach (var (module, fields) in targets)
        {
            var changed = new List<long>();
            foreach (var row in await records.ListLiveValuesAsync(module.Id, ct))
            {
                var values = RecordValueProcessor.Parse(row.ValuesJson);
                if (fields.Any(x => FromUserFields.UserOf(values, x.Basis) is { } u && (users is null || users.Contains(u))
                        && FromUserFields.KeyOf(values, x.Field) != Expected(u)))
                    changed.Add(row.Id);
            }
            foreach (var id in changed)
            {
                if (await records.GetAsync(id, ct) is not { DeleteFlag: false } record) continue;
                var before = RecordValueProcessor.Parse(record.ValuesJson);
                var after = new Dictionary<string, JsonElement?>(before);
                foreach (var (field, basis, _) in fields)
                    if (FromUserFields.UserOf(after, basis) is { } u && (users is null || users.Contains(u)))
                        after[field.Key] = FromUserFields.ValueOf(departments.TryGetValue(u, out var d) ? d : null);
                record.ValuesJson = RecordValueProcessor.Serialize(after);
                record.RowVersion = Guid.NewGuid().ToString();
                journal.MarkSilent(record);
                await records.ReplaceIndexAsync(record, RecordIndexer.Build(module, after, registry), ct);
                history.Updated(record, module, before, after);
                updated++;
            }
        }
        return updated;

        string? Expected(string user) => departments.TryGetValue(user, out var d) ? d.ToString(CultureInfo.InvariantCulture) : null;
    }
}
