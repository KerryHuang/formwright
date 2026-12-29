using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 計畫的執行紀錄只由計畫寫入（s4p 設計 §8.3、D-53）：看 <see cref="Module.PlanKey"/>，所以應用程式關閉後照樣擋；
/// 對所有人成立（系統管理員與系統身分也一樣），只有宣告的備註欄位可以改。
/// </summary>
public class PlanRunGuard(PlanCatalog catalog)
{
    public static bool IsRunLog(Module module) => module.PlanKey is not null;

    /// <summary>新增時使用者只能帶備註；帶了別的值或明細列就擋下、不執行。空值視同沒帶（表單會送出全部欄位）。</summary>
    public async Task<(JsonElement? Note, ServiceResult? Failure)> InputAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, List<DetailRowInput>>? details, CancellationToken ct)
    {
        var note = await catalog.NoteKeyAsync(module.PlanKey!, ct);
        if (details?.Values.Any(rows => rows.Count > 0) == true || values.Any(kv => kv.Key != note && !IsEmpty(kv.Value))) return (null, PlanMessages.Immutable());
        return (note is null ? null : values.GetValueOrDefault(note), null);
    }

    /// <summary>
    /// 修改時表頭只能改備註、明細完全不能動。看得到的欄位送回原值放行；看不到的欄位只要帶了就擋（不比對，免得用回應猜出值）。
    /// </summary>
    public async Task<ServiceResult?> RejectUpdateAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> saved, IReadOnlyDictionary<string, JsonElement?> input,
        IReadOnlyDictionary<string, List<DetailRowInput>>? details, EffectivePermissions perms, CancellationToken ct)
    {
        if (!IsRunLog(module)) return null;
        if (Domain.Modules.ModuleRelations.IsDetail(module) || details?.Values.Any(rows => rows.Count > 0) == true) return PlanMessages.Immutable();
        var note = await catalog.NoteKeyAsync(module.PlanKey!, ct);
        var visible = module.Blocks.SelectMany(b => b.Fields).Where(perms.CanSee).Select(f => f.Key).ToHashSet();
        return input.All(kv => kv.Key == note || visible.Contains(kv.Key) && Same(kv.Value, saved.GetValueOrDefault(kv.Key))) ? null : PlanMessages.Immutable();
    }

    /// <summary>
    /// 設計器把執行紀錄設成別的機制寫入的目標、或加會在別處改動時重算的欄位（s4p 設計 §8.3）→ 400，並指名是哪一種設定。
    /// 規則和套件驗證（AppPackageValidator 的 PlanRunLogRules）同一組。
    /// </summary>
    public static ServiceResult? Restricted(Module? module, string settingKey, string errorKey = "module") =>
        module is null || !IsRunLog(module) ? null
        : ServiceResult.Invalid(errorKey, MessageRef.Of(MessageText.PlanRunLogRestricted, module.NameI18n, MessageRef.Of(settingKey)), MessageText.PlanRunLogRestricted);

    /// <summary>同 <see cref="Restricted"/>，給逐項收集錯誤的驗證器用；不是執行紀錄回 null。</summary>
    public static MessageRef? RestrictedText(Module? module, string settingKey) =>
        module is null || !IsRunLog(module) ? null : MessageRef.Of(MessageText.PlanRunLogRestricted, module.NameI18n, MessageRef.Of(settingKey));

    /// <summary>執行紀錄的欄位設定：不能是算出來、帶出來或會被別處改動的值；參照只能是「有人用就不能刪」。<paramref name="before"/> 是修改前的設定（新增是 null）。</summary>
    public static ServiceResult? RestrictedField(Module module, FieldType type, FieldConfig config, FieldConfig? before = null)
    {
        if (!IsRunLog(module)) return null;
        var derived = config.Fill is not null || config.DefaultChain is not null || config.Lookup is not null || config.TraceTotal is not null || config.LinePick is not null
            || config.Derive is not null || config.DerivedFrom is not null || config.ScaleFrom is not null || config.ParentDefaultFieldId is not null || config.ParentFilter is not null
            || config.RefGuard is not null || config.PerUnitOfFieldId is not null || config.FromUser is not null || config.EditableAfterBooking;
        if (type is FieldType.Formula or FieldType.Rollup || derived) return Restricted(module, MessageText.PlanSettingFormula, "Config");
        // 沒寫刪除行為就是「有人用就不能刪」；明細指向表頭的參照固定跟著表頭刪
        return type == FieldType.Reference && config.Relation != ReferenceRelation.Detail && config.OnDelete is not (null or ReferenceOnDelete.Restrict) && config.OnDelete != before?.OnDelete
            ? Restricted(module, MessageText.PlanSettingOnDelete, "Config.OnDelete") : null;
    }

    internal static bool IsEmpty(JsonElement? v) => v switch
    {
        null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => true,
        { ValueKind: JsonValueKind.String } s => s.GetString()!.Length == 0,
        { ValueKind: JsonValueKind.Array } a => a.GetArrayLength() == 0,
        _ => false,
    };

    internal static bool Same(JsonElement? a, JsonElement? b)
    {
        if (IsEmpty(a) || IsEmpty(b)) return IsEmpty(a) && IsEmpty(b);
        if (a!.Value.ValueKind == JsonValueKind.Number && b!.Value.ValueKind == JsonValueKind.Number) return a.Value.GetDecimal() == b.Value.GetDecimal();
        return JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
    }
}

/// <summary>寫入後盾：請求結束前看寫入日誌，執行紀錄被計畫以外的路徑新增、改了備註以外的值或刪除，整筆回滾。</summary>
public class PlanRunBackstopStage(IWriteJournal journal, IModuleRepository modules, PlanCatalog catalog, PlanWritePermit permit) : IWriteStage
{
    public int Order => 9;

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var keys = new Dictionary<long, string?>();
        foreach (var entry in JournalView.Merge(journal.Entries))
        {
            if (!keys.TryGetValue(entry.ModuleId, out var key))
                keys[entry.ModuleId] = key = (await modules.GetByIdAsync(entry.ModuleId, includeChildren: false, ct))?.PlanKey;
            if (key is null || permit.IsWritten(entry.RecordId)) continue;
            if (entry.Kind != JournalKind.Modified || entry.AfterDeleted != entry.BeforeDeleted || entry.BeforeValues is null) return PlanMessages.Immutable();
            var note = await catalog.NoteKeyAsync(key, ct);
            var before = RecordValueProcessor.Parse(entry.BeforeValues);
            var after = RecordValueProcessor.Parse(entry.AfterValues);
            if (before.Keys.Union(after.Keys).Any(k => k != note && !PlanRunGuard.Same(before.GetValueOrDefault(k), after.GetValueOrDefault(k)))) return PlanMessages.Immutable();
        }
        return null;
    }
}

/// <summary>
/// 產出的回收判定基準（s4p 設計 §8.2 第 4 點、D-64）：所有寫入後階段跑完、提交之前才存，因為自動動作與任務規則會在建單後補東西；
/// 先把還沒寫入的歷程存進資料庫（歷程 Id 存檔後才有），再讀明細 Id 與最大歷程 Id。
/// </summary>
public class PlanBaselineStage(PlanRunState state, IPlanRepository plans, IRecordRepository records, IModuleRepository modules, IUnitOfWork uow) : IWriteStage
{
    public int Order => 100;

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        if (state.Pending.Count == 0) return null;
        await uow.CommitAsync(ct);
        var outputs = new List<PlanOutput>();
        foreach (var p in state.Pending)
        {
            var details = new List<long>();
            await CollectAsync(p.Target, [p.RecordId], details, ct);
            var history = await plans.MaxHistoryIdsAsync([p.RecordId, .. details], ct);
            outputs.Add(new PlanOutput
            {
                PlanKey = p.PlanKey, RunRecordId = p.RunRecordId, OutputModuleId = p.Target.Id, OutputRecordId = p.RecordId,
                Title = (await records.GetAsync(p.RecordId, ct))?.Title ?? "", RunLineIdsJson = JsonSerializer.Serialize(p.RunLineIds),
                DetailIdsJson = JsonSerializer.Serialize(details.Order()), MaxHistoryId = history.Count == 0 ? 0 : history.Values.Max(),
            });
        }
        state.Pending.Clear();
        plans.AddOutputs(outputs);
        await uow.CommitAsync(ct);
        return null;
    }

    /// <summary>明細與子表逐層。</summary>
    private async Task CollectAsync(Module parent, IReadOnlyList<long> parentIds, List<long> into, CancellationToken ct)
    {
        foreach (var (child, field) in await modules.ListDetailModulesAsync(parent.Key, ct))
        {
            var ids = new List<long>();
            foreach (var parentId in parentIds)
                ids.AddRange((await records.ListByRefAsync(field.Id, parentId.ToString(CultureInfo.InvariantCulture), ct)).Where(r => r.ModuleId == child.Id && !r.DeleteFlag).Select(r => r.Id));
            if (ids.Count == 0) continue;
            into.AddRange(ids);
            await CollectAsync(child, ids, into, ct);
        }
    }
}
