using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

// 唯讀檢查：入口守衛的完整性、升級預覽的一致性與夥伴解析。
public partial class IntegrationReconciler
{
    /// <summary>
    /// 輕量完整性檢查（入口守衛用，不寫任何東西）：整合建立的欄位、事件、檢查都在、為啟用，夥伴符號解析得到且欄位啟用。
    /// 回 null 代表完整；否則是原因。
    /// </summary>
    public async Task<string?> CheckIntegrityAsync(App owner, AppIntegration row, AppIntegrationDecl decl, List<App> appList, CancellationToken ct)
    {
        if (IntegrationRegistry.Items(row) is not { } items) return MessageText.Get(null, MessageText.IntegrationItemsUnreadable);
        var (world, problem) = await IntegrationWorld.LoadAsync(owner, decl, appList, apps, modules, Permissions, ct);
        if (world is null) return $"unbound: {problem}";
        if (await IntegrationIdentity.FieldsMisplacedAsync(owner, items, modules, ct, world.Fields)) return MessageText.Get(null, MessageText.IntegrationItemsUnreadable);
        foreach (var f in decl.Fields)
        {
            var name = $"{f.Module}.{f.Code}";
            var item = items.Fields.FirstOrDefault(x => x.Module == f.Module && x.Code == f.Code);
            if (item is null || !world.Fields.TryGetValue(item.FieldId, out var field)) return Why(MessageText.IntegrationFieldMissing, name);
            if (field.Status != FieldStatus.Active) return Why(MessageText.IntegrationFieldDisabled, name);
            world.FieldIds[name] = item.FieldId;
            world.FieldTypes[name] = f.Type;
        }
        foreach (var e in decl.Events)
        {
            var existing = await events.GetByKeyAsync(e.Code, ct);
            if (existing is null || !items.Events.Contains(e.Code)) return Why(MessageText.IntegrationEventMissing, e.Code);
            if (e.Active && !existing.Active && e.ActiveIsPolicy != true) return Why(MessageText.IntegrationEventDisabled, e.Code);
            var used = new HashSet<string>();
            var (input, errors) = AppEffectsCodec.ToInput(e, world.Lookups(used));
            if (input is null) return $"unbound: 事件 {e.Code}：{string.Join("；", errors)}";
            if (world.InactiveSymbol(used) is { } inactive) return $"unbound: 事件 {e.Code} 用到已停用或不存在的 {inactive}";
        }
        foreach (var c in decl.Checks)
        {
            var existing = await checks.GetByKeyAsync(c.Code, ct);
            if (existing is null || !items.Checks.Contains(c.Code)) return Why(MessageText.IntegrationCheckMissing, c.Code);
            if (c.Active && !existing.Active) return Why(MessageText.IntegrationCheckDisabled, c.Code);
            var used = new HashSet<string>();
            var (input, errors) = AppEffectsCodec.ToInput(c, world.Lookups(used));
            if (input is null) return $"unbound: 檢查 {c.Code}：{string.Join("；", errors)}";
            if (world.InactiveSymbol(used) is { } inactive) return $"unbound: 檢查 {c.Code} 用到已停用或不存在的 {inactive}";
        }
        // 轉換：在、有登記、符號解析得到（客戶自己停用不算不完整，見 EnsureAsync）
        foreach (var c in decl.Conversions ?? [])
        {
            if (!items.Conversions.Contains(c.Code) || await conversions.GetByKeyAsync(c.Code, ct) is null) return Why(MessageText.IntegrationConversionMissing, c.Code);
            if (AppFlowInstaller.ConversionInputOf(c, world.IdMap(), out var missing) is null)
                return $"unbound: 轉換 {c.Code} 用到解析不到的 {string.Join("、", missing)}";
        }
        return null;
    }

    /// <summary>
    /// 唯讀的一致性比對（升級預覽用，不建不改）：整合被擋下，或已安裝的欄位、事件、檢查和保存的宣告不一致，回原因；一致回 null。
    /// 判斷和 <see cref="EnsureAsync"/> 同一份（型別與參照目標、事件與檢查的定義）。夥伴不在、符號解析不到時不在這裡判斷；
    /// 同代號但不屬於整合的轉換（<see cref="NotOwned"/>）定義不比對（#196）。
    /// </summary>
    public async Task<string?> ConflictAsync(App owner, AppIntegration row, AppIntegrationDecl decl, List<App> appList, CancellationToken ct)
    {
        if (IntegrationRegistry.Items(row) is not { } items) return MessageText.Get(null, MessageText.IntegrationItemsUnreadable);
        if (row.Status == IntegrationStatus.Blocked) return row.Reason ?? IntegrationStatus.Blocked;
        if (!row.Installed) return null;
        var (world, _) = await IntegrationWorld.LoadAsync(owner, decl, appList, apps, modules, Permissions, ct);
        if (world is null) return null;
        if (await IntegrationIdentity.FieldsMisplacedAsync(owner, items, modules, ct, world.Fields)) return MessageText.Get(null, MessageText.IntegrationItemsUnreadable);
        foreach (var f in decl.Fields)
        {
            var name = $"{f.Module}.{f.Code}";
            if (items.Fields.FirstOrDefault(x => x.Module == f.Module && x.Code == f.Code) is not { } item || !world.Fields.TryGetValue(item.FieldId, out var field)) continue;
            if (ConfigOf(f, world) is { } config && FieldConflicts(field, f, config)) return Why(MessageText.IntegrationFieldConflict, name);
            world.FieldIds[name] = item.FieldId;
            world.FieldTypes[name] = f.Type;
        }
        foreach (var e in decl.Events.Where(e => items.Events.Contains(e.Code)))
            if (await events.GetByKeyAsync(e.Code, ct) is { } existing && AppEffectsCodec.ToInput(e, world.Lookups([])).Input is { } declared
                && (await FitFromStatesAsync(declared, e.Code, ct)).Input is { } input   // 和安裝、調和同一套正規化（D-52，審查 R9）
                && world.ModuleIds.TryGetValue(e.Source, out var sourceId) && EventConflicts(existing, input, sourceId, items))
                return Why(MessageText.IntegrationEventConflict, e.Code);
        foreach (var c in decl.Checks.Where(c => items.Checks.Contains(c.Code)))
            if (await checks.GetByKeyAsync(c.Code, ct) is { } existing && AppEffectsCodec.ToInput(c, world.Lookups([])).Input is { } input && CheckConflicts(existing, input))
                return Why(MessageText.IntegrationCheckConflict, c.Code);
        foreach (var c in (decl.Conversions ?? []).Where(c => items.Conversions.Contains(c.Code)))
            if (await OwnedConversionAsync(items, c.Code, ct) is { } existing && AppFlowInstaller.ConversionInputOf(c, world.IdMap()) is { } input
                && await ConversionConflictsAsync(existing, input, ct))
                return Why(MessageText.IntegrationConversionConflict, c.Code);
        return null;
    }

    /// <summary>
    /// 新宣告引用的夥伴模組或欄位解析不到（T51）：回那個夥伴的應用程式 id。夥伴沒開（不存在或已關閉）不判斷，照「沒安裝過」只換宣告。
    /// 擁有者自己的新欄位還不存在，解析時當成有。
    /// </summary>
    public async Task<string?> UnboundPartnerAsync(App owner, AppIntegrationDecl decl, List<App> appList, CancellationToken ct)
    {
        var open = decl.With.Where(w => appList.FirstOrDefault(a => a.Key == w.Id) is { Status: AppStatus.Open }).ToList();
        if (open.Count == 0) return null;
        foreach (var w in open)
            if (w.Modules.FirstOrDefault(m => appList.First(a => a.Key == w.Id).Modules.All(x => x.Code != m)) is not null) return w.Id;
        var partial = decl with { With = open };
        var (world, _) = await IntegrationWorld.LoadAsync(owner, partial, appList, apps, modules, Permissions, ct);
        if (world is null) return open[0].Id;
        foreach (var f in decl.Fields)
        {
            // derive 寫到擁有者自己的欄位，可能是這次升版才新增、還沒有 Id：不能因此判成夥伴解析不到
            if (f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("derive", out var derive) && derive.ValueKind == JsonValueKind.Array)
                foreach (var map in derive.EnumerateArray())
                    if (map.TryGetProperty("to", out var to) && to.GetString() is { } own && !own.Contains('/')) world.FieldIds.TryAdd(own, -1);
            if (f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("derivedFrom", out var derivedFrom) && derivedFrom.ValueKind == JsonValueKind.Object)
                foreach (var name in new[] { "trace", "field" })
                    if (derivedFrom.TryGetProperty(name, out var v) && v.GetString() is { } own && !own.Contains('/')) world.FieldIds.TryAdd(own, -1);
            if (ConfigString(f, "app") is { } app && open.Any(w => w.Id == app) && ConfigOf(f, world) is null) return app;
            world.FieldIds.TryAdd($"{f.Module}.{f.Code}", -1);
            world.FieldTypes.TryAdd($"{f.Module}.{f.Code}", f.Type);
        }
        var missing = new List<string>();
        var lookups = new AppReportCodec.Lookups(
            code => world.ModuleKeys.GetValueOrDefault(code) ?? Miss(code),
            name => world.FieldIds.TryGetValue(name, out var id) ? id : MissId(name),
            name => world.OptionIds.TryGetValue(name, out var id) ? id : MissId(name),
            name => world.FieldTypes.TryGetValue(name, out var t) ? t : null);
        foreach (var e in decl.Events) AppEffectsCodec.ToInput(e, lookups);
        foreach (var c in decl.Checks) AppEffectsCodec.ToInput(c, lookups);
        return missing.FirstOrDefault(m => open.Any(w => w.Id == m));

        string? Miss(string symbol)
        {
            if (symbol.IndexOf('/') is var slash and > 0) missing.Add(symbol[..slash]);
            return null;
        }
        long? MissId(string symbol)
        {
            Miss(symbol);
            return null;
        }
    }
}
