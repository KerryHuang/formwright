using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>
/// 請求範圍的履約欄位人工輸入（s2e 設計 §4.4「人工輸入的寫入路徑」第 1、2 點）：明細寫入時，履約欄位只豁免 Config.ReadOnly，
/// 和保存值不同的輸入記在這裡（記錄物件、欄位、輸入值），欄位本身照唯讀保留舊值。記錄 Id 在存檔後才有，所以存物件。
/// 依日誌的 Generation 區分請求（Demo 產生器同一個 scope 連送多個請求）。
/// 是不是系統寫入在收集當下就記（vg1 設計 §7.4）：寫入階段已經離開系統身分，那時再判斷會認錯。
/// </summary>
public sealed class TraceTotalInputs(IWriteJournal journal, ISystemIdentity system)
{
    /// <summary>CanSee 是輸入者看不看得到這一列所屬模組的欄位；BySystem 是系統寫入（系統身分，或值由系統填入）。</summary>
    public sealed record Item(Record Record, long FieldId, decimal Value, Func<Field, bool> CanSee, bool BySystem);

    private readonly List<Item> _items = [];
    private int _generation = -1;

    public void Add(Record record, long fieldId, decimal value, Func<Field, bool> canSee, bool systemFilled)
    {
        Sync();
        _items.RemoveAll(x => ReferenceEquals(x.Record, record) && x.FieldId == fieldId);
        _items.Add(new Item(record, fieldId, value, canSee, systemFilled || system.Active));
    }

    public IReadOnlyList<Item> Items
    {
        get
        {
            Sync();
            return _items;
        }
    }

    private void Sync()
    {
        if (_generation == journal.Generation) return;
        _items.Clear();
        _generation = journal.Generation;
    }
}

/// <summary>
/// 履約欄位目前有沒有適用的 Active 來源（§4.4「基準量」、s2e-b1 §4.12）：來源列所屬的整合此刻推導為運作中（同積木包的頂層來源看應用程式開著）
/// （<see cref="IntegrationReconciler.IsRunningAsync"/>），而且這一列符合來源的適用條件（沒有 where 時一律符合）。
/// 有的欄位不能人工改基準量。where 判斷不到值（參照空白、指向已刪除、沒有值）當不符合；判斷用的欄位失效回 null（呼叫端 fail closed）。
/// </summary>
public sealed class TraceTotalActivity(IAppRepository apps, IntegrationReconciler reconciler, IModuleRepository modules,
    ConversionService.ConversionLineFilter filter)
{
    /// <summary>所屬整合運作中的來源列。整合讀不出來（#578）的也算：分不出它是不是還在計算，不能因此開放人工改。</summary>
    public async Task<List<TraceTotalSource>> ActiveSourcesAsync(IReadOnlyCollection<TraceTotalSource> sources, CancellationToken ct)
    {
        var result = new List<TraceTotalSource>();
        if (sources.Count == 0) return result;
        var rows = await apps.ListIntegrationsAsync(ct);
        var appList = await apps.ListAsync(ct);
        foreach (var group in sources.GroupBy(s => (s.AppId, s.IntegrationCode)))
        {
            // 同積木包的頂層來源（s3c K-04）：應用程式開著就運作
            if (group.Key.IntegrationCode == IntegrationReconciler.PackageSourceCode)
            {
                if (appList.FirstOrDefault(a => a.Id == group.Key.AppId) is { Status: AppStatus.Open }) result.AddRange(group);
                continue;
            }
            var row = rows.FirstOrDefault(r => r.AppId == group.Key.AppId && r.Code == group.Key.IntegrationCode);
            if (row is null) continue;
            var unreadable = appList.FirstOrDefault(a => a.Id == row.AppId) is { } owner && IntegrationDeclarations.Damage(owner, row) is not null;
            if (unreadable || await reconciler.IsRunningAsync(row, appList, ct)) result.AddRange(group);
        }
        return result;
    }

    /// <summary>
    /// 操作者能不能判斷這一列的 <paramref name="field"/> 由不由系統計算（vg1 設計 §7.4）：運作中來源的條件欄位、via 欄位與它指向的模組都看得到，
    /// 這一列的 via 記錄也在範圍內。沒有條件要判斷（沒有來源，或有來源不設條件）時 true。不能判斷就不列為可手填、手填一律擋，
    /// 不看條件成不成立。條件的定義本身失效交給 <see cref="LockedAsync"/> 回報。
    /// </summary>
    public async Task<bool> CanJudgeAsync(Module target, Field field, IReadOnlyList<TraceTotalSource> active, Func<Field, bool> canSee,
        IReadOnlyDictionary<string, System.Text.Json.JsonElement?> values, CancellationToken ct)
    {
        var mine = active.Where(s => s.TargetFieldId == field.Id).ToList();
        if (mine.Any(s => s.Where is null)) return true;
        foreach (var w in mine.Select(s => s.Where!))
        {
            if (await TraceTotalCalculator.WhereBrokenAsync(target, w, modules, ct) is not null) continue;
            if (await filter.OperatorAccessAsync([ConditionOf(w)], target, canSee, forMessage: false, ct) is not { } view
                || !await filter.ViaInScopeAsync(target, view, values, ct)) return false;
        }
        return true;
    }

    /// <summary>
    /// 每一列有哪些 <paramref name="fields"/> 可以人工改（讀取用，順序同 <paramref name="rows"/>）：沒有適用的運作中來源，而且操作者能判斷。
    /// 結果和逐列問 <see cref="CanJudgeAsync"/> 且 <see cref="LockedAsync"/> 為 false 相同，但定義與授權每個欄位只看一次、
    /// 各列指向的記錄一次讀完（vg1 設計 §10）。
    /// </summary>
    public async Task<IReadOnlyList<IReadOnlyList<Field>>> OpenFieldsAsync(Module target, IReadOnlyList<Field> fields, IReadOnlyList<TraceTotalSource> active,
        Func<Field, bool> canSee, IReadOnlyList<IReadOnlyDictionary<string, System.Text.Json.JsonElement?>> rows, CancellationToken ct)
    {
        var open = rows.Select(_ => new List<Field>()).ToList();
        foreach (var field in fields)
        {
            var mine = active.Where(s => s.TargetFieldId == field.Id).ToList();
            if (mine.Any(s => s.Where is null)) continue;
            var broken = false;
            foreach (var s in mine) broken |= await TraceTotalCalculator.WhereBrokenAsync(target, s.Where!, modules, ct) is not null;
            if (broken) continue;
            var conditions = mine.Select(s => ConditionOf(s.Where!)).ToList();
            var view = conditions.Count == 0 ? ConversionService.ConversionLineFilter.ReaderView.NoCondition
                : await filter.OperatorAccessAsync(conditions, target, canSee, forMessage: false, ct);
            if (view is null) continue;
            await filter.PreloadAsync(target, view, rows, ct);
            for (var i = 0; i < rows.Count; i++)
            {
                if (!await filter.ViaInScopeAsync(target, view, rows[i], ct)) continue;
                var locked = false;
                foreach (var c in conditions) locked = locked || await filter.ReaderMatchesAsync(c, target, view, rows[i], ct);
                if (!locked) open[i].Add(field);
            }
        }
        return open;
    }

    private static ConversionLineWhere ConditionOf(TraceTotalWhere w) => new(w.ViaFieldId, w.FieldId, w.In);

    /// <summary>
    /// 這一列的 <paramref name="field"/> 有沒有適用的運作中來源：true 鎖住、false 可人工改、null 判斷用的欄位失效。
    /// <paramref name="target"/> 是欄位所在模組（已載入區塊與欄位），<paramref name="values"/> 是這一列的值。
    /// </summary>
    public async Task<bool?> LockedAsync(Module target, Field field, IReadOnlyList<TraceTotalSource> active,
        IReadOnlyDictionary<string, System.Text.Json.JsonElement?> values, CancellationToken ct)
    {
        var mine = active.Where(s => s.TargetFieldId == field.Id).ToList();
        if (mine.Any(s => s.Where is null)) return true;
        foreach (var s in mine)
        {
            var w = s.Where!;
            if (await TraceTotalCalculator.WhereBrokenAsync(target, w, modules, ct) is not null) return null;
            if (await filter.MatchesAsync(ConditionOf(w), target, values, ct)) return true;
        }
        return false;
    }
}
