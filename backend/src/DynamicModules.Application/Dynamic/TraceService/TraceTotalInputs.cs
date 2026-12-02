using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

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
/// 履約欄位目前有沒有適用的 Active 來源（§4.4「基準量」）：來源列所屬的整合此刻推導為運作中（<see cref="IntegrationReconciler.IsRunningAsync"/>）。
/// 有的欄位不能人工改基準量。
/// </summary>
public sealed class TraceTotalActivity(IAppRepository apps, IntegrationReconciler reconciler)
{
    public async Task<HashSet<long>> ActiveTargetFieldsAsync(IReadOnlyCollection<TraceTotalSource> sources, CancellationToken ct)
    {
        var result = new HashSet<long>();
        if (sources.Count == 0) return result;
        var rows = await apps.ListIntegrationsAsync(ct);
        var appList = await apps.ListAsync(ct);
        foreach (var group in sources.GroupBy(s => (s.AppId, s.IntegrationCode)))
        {
            var row = rows.FirstOrDefault(r => r.AppId == group.Key.AppId && r.Code == group.Key.IntegrationCode);
            if (row is not null && await reconciler.IsRunningAsync(row, appList, ct))
                result.UnionWith(group.Select(s => s.TargetFieldId));
        }
        return result;
    }
}
