using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Views;

namespace DynamicModules.Application.Dynamic.ViewService.Data;

/// <summary>Display 是顯示方式；Config 是看板設定（清單為 null），卡片與顏色欄位同 Columns 剔除失效與看不到的欄位。</summary>
public record ViewResponse(
    long Id, I18nText Name, bool Shared, bool IsOwner, List<long> Columns, JsonElement? Filter, List<ViewSort> Sort,
    bool IsDefault, List<long> StaleFieldIds, string Display = ViewDisplay.List, JsonElement? Config = null, bool MineOnly = false);

public static class ViewMapper
{
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// 回應用：把已停用、我看不到、不可篩選、不可排序的欄位從 Columns、Filter、Sort 剔除；資料庫內容不改。
    /// StaleFieldIds 只列已停用、不再開放篩選或排序的欄位；我看不到的欄位（如沒有金額軸時的金額）靜靜剔除，不列入。
    /// 共用檢視沒有擁有者，以建立者視為 IsOwner。
    /// </summary>
    public static ViewResponse ToResponse(this ListView v, Module module, string userId, EffectivePermissions p)
    {
        var fields = module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var stale = new List<long>();

        bool Active(long id) => fields.TryGetValue(id, out var f) && f.Status == FieldStatus.Active && p.CanSee(f);
        bool Hidden(long id) => fields.TryGetValue(id, out var f) && f.Status == FieldStatus.Active && !p.CanSee(f);
        void MarkStale(long id)
        {
            if (!Hidden(id)) stale.Add(id);
        }
        bool Filterable(long id) =>
            Active(id) && fields[id].Config.IsFilterable && FieldTypeCapabilities.SupportsFilter(fields[id].Type);
        bool Sortable(long id) =>
            Active(id) && fields[id].Config.IsSortable && FieldTypeCapabilities.SupportsSort(fields[id].Type);

        List<T> Keep<T>(List<T> items, Func<T, long> id, Func<long, bool> ok)
        {
            var kept = new List<T>();
            foreach (var item in items)
                if (ok(id(item))) kept.Add(item);
                else MarkStale(id(item));
            return kept;
        }

        // 只顯示組好文字的欄位（計畫執行紀錄的產出單號）可以當欄位，不能篩選與排序
        bool Shown(long id) => fields.TryGetValue(id, out var f) && f.Status == FieldStatus.Active && p.CanShow(f);
        var columns = Keep(v.Columns, id => id, Shown);
        var sort = Keep(v.Sort, s => s.Field, Sortable);
        JsonElement? filter = null;
        if (v.Filter is { } raw)
        {
            var node = StripFilter(JsonNode.Parse(raw.GetRawText()), Filterable, MarkStale);
            filter = node is null ? null : JsonSerializer.SerializeToElement(node);
        }

        JsonElement? config = null;
        if (RecordBoardConfig.Read(v.ConfigJson) is { } board)
        {
            // 分欄欄位照原樣回（失效或看不到時看板 API 會拒絕，畫面據此提示）；卡片與顏色欄位剔除
            var cards = Keep(board.Cards.ToList(), id => id, Active);
            long? color = board.ColorBy is { } c && Active(c) ? c : null;
            if (board.ColorBy is { } lost && color is null) MarkStale(lost);
            if (!Active(board.GroupBy)) MarkStale(board.GroupBy);
            config = JsonSerializer.SerializeToElement(board with { CardFields = cards, ColorBy = color }, ConfigJson);
        }

        var isOwner = v.OwnerUserId is null ? v.CreatedUserId == userId : v.OwnerUserId == userId;
        return new(v.Id, v.NameI18n, v.OwnerUserId is null, isOwner, columns, filter, sort, v.IsDefault,
            stale.Distinct().ToList(), v.Display, config, v.MineOnly);
    }

    /// <summary>失效的條件整個移除，群組變空也移除；格式不認得的節點原樣保留（儲存時已驗過）。</summary>
    private static JsonNode? StripFilter(JsonNode? node, Func<long, bool> filterable, Action<long> markStale)
    {
        if (node is not JsonObject obj) return node;
        if (obj.Count == 1 && obj.First() is { Key: "all" or "any", Value: JsonArray children } group)
        {
            var kept = new JsonArray();
            foreach (var child in children.ToList())
                if (StripFilter(child, filterable, markStale) is { } k) kept.Add(k.DeepClone());
            return kept.Count == 0 ? null : new JsonObject { [group.Key] = kept };
        }

        if (obj["field"] is JsonValue f && f.TryGetValue<long>(out var id) && !filterable(id))
        {
            markStale(id);
            return null;
        }
        return obj;
    }
}
