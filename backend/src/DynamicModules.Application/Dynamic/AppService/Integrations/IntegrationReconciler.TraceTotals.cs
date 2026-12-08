using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

// 履約來源：安裝段、宣告解析成來源列、同步與重算。
public partial class IntegrationReconciler
{
    // ---- 履約來源（s2e §4.4）：夥伴欄位要宣告 traceTotal 並在 accepts 同意本整合；來源列與宣告同步，增刪時同一交易整批重算 ----
    private async Task<string?> EnsureTraceTotalsAsync(
        App owner, AppIntegrationDecl decl, IntegrationWorld world, IntegrationItems created, CancellationToken ct)
    {
        var desired = new List<TraceTotalSource>();
        foreach (var t in decl.TraceTotals ?? [])
        {
            if (await TraceSourceOfAsync(owner, decl, t, world, ct) is not { } source)
                return $"unbound: 履約來源 {t.Target} 用到解析不到的欄位或模組";
            if (world.Fields.GetValueOrDefault(source.TargetFieldId)?.Config.TraceTotal is not { } total
                || !total.Accepts.Any(a => a.App == owner.Key && a.Integration == decl.Code))
                return Why(MessageText.IntegrationTraceTotalNotAccepted, t.Target);
            // 自動轉移驗證第 3 條（跨積木包）：履約來源的狀態判斷模組不能有自動轉移（否則來源狀態會被系統依數量切換，形成迴圈）
            if ((await modules.GetByIdAsync(source.StateModuleId, true, ct)) is { Workflow: { } stateFlow } stateModule && stateFlow.AutoTransitions.Any())
                return AutoConflict(t.Target, stateModule.Key);
            desired.Add(source);
            created.TraceTotals.Add(t.Target);
        }
        await SyncTraceSourcesAsync(owner.Id, decl.Code, desired, ct);
        return null;
    }

    /// <summary>
    /// 一條 traceTotals 宣告解析成來源列：target 是夥伴欄位、module 與 trace、sum 是擁有者（含本整合新增的欄位）；
    /// module 是明細時狀態看它的表頭。任一符號解析不到、或 sum 是履約欄位回 null（整合 unbound）。
    /// </summary>
    private async Task<TraceTotalSource?> TraceSourceOfAsync(App owner, AppIntegrationDecl decl, AppTraceTotal t, IntegrationWorld world, CancellationToken ct)
    {
        if (!world.FieldIds.TryGetValue(t.Target, out var targetId) || !world.Fields.TryGetValue(targetId, out var target)
            || target.Status != FieldStatus.Active
            || !world.OwnerModules.TryGetValue(t.Module, out var source)
            || !world.FieldIds.TryGetValue(t.Trace, out var traceId) || !world.FieldIds.TryGetValue(t.Sum, out var sumId)
            || world.Fields.TryGetValue(sumId, out var sum) && sum.Config.TraceTotal is not null)   // 履約欄位不能當合計（§4.4「其他」）
            return null;
        var stateModule = source;
        var stateCode = t.Module;
        if (Domain.Modules.ModuleRelations.ParentKeyOf(source) is { } parentKey)
        {
            var parent = world.OwnerModules.FirstOrDefault(kv => kv.Value.Key == parentKey);
            if (parent.Value is null) return null;
            (stateCode, stateModule) = (parent.Key, parent.Value);
        }
        var states = new List<long>();
        foreach (var code in t.States ?? [])
        {
            if (!world.OptionIds.TryGetValue($"{stateCode}.{code}", out var optionId)) return null;
            states.Add(optionId);
        }
        TraceTotalWhere? where = null;
        if (t.Where is not null && (where = await WhereOfAsync(t.Where, target, world, ct)) is null) return null;
        return new TraceTotalSource
        {
            TargetFieldId = targetId, TargetModuleId = target.ModuleId, AppId = owner.Id, IntegrationCode = decl.Code,
            SourceModuleId = source.Id, TraceFieldId = traceId, SumFieldId = sumId,
            StatesMode = t.States is null ? TraceTotalSource.NonCancelled : TraceTotalSource.Explicit, States = states, StateModuleId = stateModule.Id,
            Where = where
        };
    }

    /// <summary>
    /// 適用條件解析（s2e §4.12）：via 是目標欄位所在模組的模組參照、條件欄位是 via 目標模組（沒有 via 時是目標模組）的下拉、
    /// in 都是它的選項。任一不成立回 null（整合 unbound）。
    /// </summary>
    private async Task<TraceTotalWhere?> WhereOfAsync(AppConversionWhere w, Field target, IntegrationWorld world, CancellationToken ct)
    {
        var dot = w.Field.LastIndexOf('.');
        if (dot <= 0 || !world.FieldIds.TryGetValue(w.Field, out var fieldId)) return null;
        // 主檔符號只有 Id（IntegrationWorld 不載入主檔模組），從模組讀欄位定義
        var field = world.Fields.GetValueOrDefault(fieldId)
            ?? (await modules.GetByFieldIdAsync(fieldId, ct))?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId);
        if (field is null || field.Status != FieldStatus.Active || field.Type != FieldType.Enum) return null;
        var prefix = w.Field[..dot];
        long? viaId = null;
        if (w.Via is not null)
        {
            if (!world.FieldIds.TryGetValue(w.Via, out var v) || !world.Fields.TryGetValue(v, out var via) || via.ModuleId != target.ModuleId
                || via.Status != FieldStatus.Active || via.Type != FieldType.Reference || via.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } rt
                || !world.ModuleKeys.TryGetValue(prefix, out var holderKey) || rt.Key != holderKey) return null;
            viaId = v;
        }
        else if (field.ModuleId != target.ModuleId) return null;
        var options = new List<long>();
        foreach (var code in w.In)
        {
            if (!world.OptionIds.TryGetValue($"{prefix}.{code}", out var optionId)) return null;
            options.Add(optionId);
        }
        return options.Count == 0 ? null : new TraceTotalWhere(viaId, fieldId, options);
    }

    /// <summary>
    /// 來源列與宣告同步（§4.4「來源列的增刪」）：多的刪、少的加；有增刪時同一交易對受影響目標模組整批重算（只寫回、不檢查上下限）。
    /// </summary>
    private async Task SyncTraceSourcesAsync(long appId, string code, List<TraceTotalSource> desired, CancellationToken ct)
    {
        static string Sig(TraceTotalSource s) =>
            $"{s.TargetFieldId}|{s.SourceModuleId}|{s.TraceFieldId}|{s.SumFieldId}|{s.StatesMode}|{string.Join(',', s.States)}|{s.StateModuleId}"
            + (s.Where is { } w ? $"|{w.ViaFieldId}:{w.FieldId}:{string.Join(',', w.In)}" : "");   // 適用條件（審查 M2：只差 where 的升級也要更新來源列）
        var existing = await traceTotals.ListSourcesOfAsync(appId, code, ct);
        var want = desired.Select(Sig).ToHashSet();
        var have = existing.Select(Sig).ToHashSet();
        var removed = existing.Where(s => !want.Contains(Sig(s))).ToList();
        var added = desired.Where(s => !have.Contains(Sig(s))).ToList();
        if (removed.Count == 0 && added.Count == 0) return;
        foreach (var s in removed) traceTotals.RemoveSource(s);
        foreach (var s in added)
        {
            s.StampCreated(user.UserId, time.Now);
            traceTotals.AddSource(s);
        }
        await uow.CommitAsync(ct);
        if (await RecomputeAsync(TraceService.TraceTotalRecompute.TargetsOf(removed.Concat(added)), ct) is { } broken)
            services.GetRequiredService<ILogger<IntegrationReconciler>>().LogWarning("履約來源列同步後的重算有目標模組依賴失效、未寫回（{App}/{Integration}）：{Reason}", appId, code, broken.Resolve(I18nText.FallbackLocale));
    }

    /// <summary>開一個重算批次範圍（見 <see cref="TraceService.TraceTotalRecompute.BeginBatch"/>）：跨多個整合或多次重算的入口包住整段，最後呼叫 CompleteAsync。</summary>
    internal TraceService.TraceTotalRecompute.Batch BeginRecomputeBatch() =>
        services.GetRequiredService<TraceService.TraceTotalRecompute>().BeginBatch();

    /// <summary>整批重算（延遲取得：重算服務經履約快照間接依賴本調和器）。</summary>
    internal Task<MessageRef?> RecomputeAsync(IEnumerable<long> moduleIds, CancellationToken ct, string cause = Domain.Entities.Dynamic.HistoryCauses.Recompute) =>
        services.GetRequiredService<TraceService.TraceTotalRecompute>().RecomputeModulesAsync(moduleIds, ct, cause);
}
