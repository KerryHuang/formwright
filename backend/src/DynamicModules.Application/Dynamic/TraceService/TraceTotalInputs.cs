using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>
/// 請求範圍的履約欄位人工輸入（s2e 設計 §4.4「人工輸入的寫入路徑」第 1、2 點）：明細寫入時，履約欄位只豁免 Config.ReadOnly，
/// 和保存值不同的輸入記在這裡（記錄物件、欄位、輸入值），欄位本身照唯讀保留舊值。記錄 Id 在存檔後才有，所以存物件。
/// 依日誌的 Generation 區分請求（Demo 產生器同一個 scope 連送多個請求）。
/// </summary>
public sealed class TraceTotalInputs(IWriteJournal journal)
{
    private readonly List<(Record Record, long FieldId, decimal Value)> _items = [];
    private int _generation = -1;

    public void Add(Record record, long fieldId, decimal value)
    {
        Sync();
        _items.RemoveAll(x => ReferenceEquals(x.Record, record) && x.FieldId == fieldId);
        _items.Add((record, fieldId, value));
    }

    public IReadOnlyList<(Record Record, long FieldId, decimal Value)> Items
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
    /// <summary>所屬整合運作中的來源列。</summary>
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
            if (row is not null && await reconciler.IsRunningAsync(row, appList, ct)) result.AddRange(group);
        }
        return result;
    }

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
            if (await filter.MatchesAsync(new ConversionLineWhere(w.ViaFieldId, w.FieldId, w.In), target, values, ct)) return true;
        }
        return false;
    }
}
