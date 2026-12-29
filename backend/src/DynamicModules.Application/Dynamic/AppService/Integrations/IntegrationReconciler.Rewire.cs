using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

// 升級時沒列出、但引用的欄位換了登記的整合：重新接線（#557）。
public partial class IntegrationReconciler
{
    /// <summary>
    /// 一個整合的宣告此刻解析出來的結果（欄位設定、事件）；套用前後各取一次，只改有變的部分。
    /// 存檔檢查只讀得到擁有者模組自己整合的欄位（套件驗證擋下），不用改接；轉換不改接，交給調和判定。
    /// </summary>
    public sealed record Wiring(Dictionary<string, FieldConfig> Fields, Dictionary<string, EventInput> Events);

    public async Task<Wiring?> WiringAsync(App owner, AppIntegration row, AppIntegrationDecl decl, List<App> appList, CancellationToken ct)
    {
        var (world, _) = await IntegrationWorld.LoadAsync(owner, decl, appList, apps, modules, Permissions, ct);
        if (world is null) return null;
        var items = IntegrationItems.Parse(row.ItemsJson);
        foreach (var f in decl.Fields)
            if (items.Fields.FirstOrDefault(x => x.Module == f.Module && x.Code == f.Code) is { } own)
            {
                world.FieldIds[$"{f.Module}.{f.Code}"] = own.FieldId;
                world.FieldTypes[$"{f.Module}.{f.Code}"] = f.Type;
            }
        var wiring = new Wiring([], []);
        foreach (var f in decl.Fields)
            if (ConfigOf(f, world) is { } config) wiring.Fields[$"{f.Module}.{f.Code}"] = config;
        foreach (var e in decl.Events)
            if (AppEffectsCodec.ToInput(e, world.Lookups([])).Input is { } declared && (await FitFromStatesAsync(declared, e.Code, ct)).Input is { } input)
                wiring.Events[e.Code] = input;
        return wiring;
    }

    /// <summary>
    /// 把已安裝的整合改接到套用後解析出來的欄位（#557）。宣告沒變，只改解析結果不同的部分：欄位只換不同的那幾個設定屬性、
    /// 標籤與其他設定保留現值；事件只有客戶沒改過（和套用前的解析一致）才改，名稱、開關與政策保留現值。
    /// 解析不到的不在這裡處理，交給最後的調和判定。Changed 代表解析結果有變（要跟著調和），Failure 不是 null 代表整批回滾。
    /// </summary>
    public async Task<(bool Changed, string? Failure)> RewireAsync(
        App owner, AppIntegration row, AppIntegrationDecl decl, Wiring before, List<App> appList, CancellationToken ct)
    {
        if (await WiringAsync(owner, row, decl, appList, ct) is not { } after || Serialize(after) == Serialize(before)) return (false, null);
        return (true, await ApplyWiringAsync(row, decl, before, after, ct));
    }

    private async Task<string?> ApplyWiringAsync(AppIntegration row, AppIntegrationDecl decl, Wiring before, Wiring after, CancellationToken ct)
    {
        var items = IntegrationItems.Parse(row.ItemsJson);
        foreach (var f in decl.Fields)
        {
            var name = $"{f.Module}.{f.Code}";
            if (!before.Fields.TryGetValue(name, out var was) || !after.Fields.TryGetValue(name, out var now) || Serialize(was) == Serialize(now)) continue;
            if (items.Fields.FirstOrDefault(x => x.Module == f.Module && x.Code == f.Code) is not { } item
                || await modules.GetByFieldIdAsync(item.FieldId, ct) is not { } holder
                || (await modules.GetByIdAsync(holder.Id, includeChildren: true, ct))?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(x => x.Id == item.FieldId)
                    is not { } field) continue;
            var updated = await sender.Send(
                new FieldService.Commands.UpdateField.UpdateFieldRequest(field.Id, field.Type, field.LabelI18n, Moved(field.Config, was, now), field.BlockId), ct);
            if (!updated.IsSuccess) return $"欄位 {name}：{Describe(updated)}";
        }
        foreach (var code in items.Events)
        {
            if (!before.Events.TryGetValue(code, out var was) || !after.Events.TryGetValue(code, out var now)
                || Serialize(was.Definition) == Serialize(now.Definition)) continue;
            if (await events.GetByKeyAsync(code, ct) is not { } existing || EventConflicts(existing, was, existing.SourceModuleId, items)) continue;
            var updated = await sender.Send(
                new UpdateEventRequest(code, KeepPolicies(now, existing) with { Name = existing.NameI18n, Active = existing.Active }, FromPackage: true), ct);
            if (!updated.IsSuccess) return $"事件 {code}：{Describe(updated)}";
        }
        return null;
    }

    /// <summary>只把解析結果有變的頂層屬性換到現值上，客戶改過的其他設定不動。</summary>
    private static FieldConfig Moved(FieldConfig current, FieldConfig before, FieldConfig after)
    {
        static JsonObject Node(FieldConfig c) => JsonSerializer.SerializeToNode(c)!.AsObject();
        var (result, was, now) = (Node(current), Node(before), Node(after));
        foreach (var key in was.Select(p => p.Key).Union(now.Select(p => p.Key)).ToList())
            if (!JsonNode.DeepEquals(was[key], now[key])) result[key] = now[key]?.DeepClone();
        return result.Deserialize<FieldConfig>()!;
    }
}
