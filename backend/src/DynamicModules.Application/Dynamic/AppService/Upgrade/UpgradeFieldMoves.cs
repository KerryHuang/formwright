using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Upgrade;

/// <summary>
/// 整合欄位換了來源（#575）：預覽列出搬了哪個欄位、幾筆既有記錄有舊值（舊值留在原欄位，不搬）、哪些欄位與事件會改讀新欄位。
/// 判斷看「這個符號套用前後各解析到哪個欄位」（<see cref="IntegrationWorld"/> 同名時取最後建立、還在的），和原本的來源這次有沒有一起更新無關。兩種情形會換：
/// 另一個整合新宣告了它；或目前的來源在新版拿掉它，退回另一個整合原本就有的欄位。
/// 預覽逐個項目說「勾它會怎樣」；套用、調和都做完後以「應用程式、模組、欄位代號」為單位再解析一次，一個欄位只有一筆結果，寫真正接手的整合。
/// </summary>
public sealed class UpgradeFieldMoves(
    IAppRepository apps, IModuleRepository modules, IRecordRepository records, IEventRepository events,
    IntegrationReconciler integrations, Common.Localization.IMessageCatalog messages, RequestLocale locale)
{
    /// <summary>套用前的一個欄位符號：實際解析到的欄位與提供它的整合、那個欄位有值的筆數、現在讀它而可能改讀的（含別的應用程式的）。</summary>
    public sealed record Snapshot(
        long AppId, string Module, string Code, long OldFieldId, string Label, string From, int Count, IReadOnlyList<IntegrationReconciler.WiredItem> Readers);

    /// <summary>這一次預覽或結果載入過的模組，同一個模組只讀一次。</summary>
    private readonly Dictionary<long, Module?> _loaded = [];

    /// <returns>附上影響說明的項目，與給 <see cref="CompletedAsync"/> 的套用前快照（一個欄位一筆）。</returns>
    public async Task<(List<UpgradeItemResponse> Items, List<Snapshot> Before)> PreviewAsync(App app, AppPackageData n, List<UpgradeItemResponse> items, CancellationToken ct)
    {
        _loaded.Clear();
        var before = new Dictionary<(string Module, string Code), Snapshot>();
        var applicable = items.Where(i => i.Section == "integrations" && i.Applicable).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        if (applicable.Count == 0) return (items, []);
        var rows = await apps.ListIntegrationsAsync(ct);
        var mine = rows.Where(r => r.AppId == app.Id).ToList();
        var appList = await apps.ListAsync(ct);
        string NameOf(string code) => (n.Integrations.FirstOrDefault(d => d.Code == code)?.Name ?? IntegrationRegistry.Declaration(app, code)?.Name) is { } name ? Text(name) : code;
        async Task<Snapshot> SnapshotAsync((AppIntegration From, Module Module, Field Field) now, string module, string code) =>
            before.TryGetValue((module, code), out var known) ? known : before[(module, code)] = new Snapshot(app.Id, module, code, now.Field.Id,
                $"{Text(now.Module.NameI18n)} · {Text(now.Field.LabelI18n)}", NameOf(now.From.Code),
                await records.CountByModuleAsync(now.Module.Id, ct) - await records.CountLiveMissingValueAsync(now.Module.Id, now.Field.Key, ct),
                await ReadersAsync(app, n, applicable, rows, appList, $"{app.Key}/{module}.{code}", now.Field.Id, ct));

        var impacts = new Dictionary<string, List<UpgradeImpact>>(StringComparer.Ordinal);
        void Tell(string item, Snapshot s, string to) =>
            (impacts.TryGetValue(item, out var list) ? list : impacts[item] = []).AddRange(Impacts(s, to, s.Readers.Where(r => r.Listed).ToList()));
        foreach (var target in n.Integrations.Where(d => applicable.Contains($"integration:{d.Code}")))
        {
            var row = mine.FirstOrDefault(r => r.Code == target.Code);
            var own = row is { Installed: true } ? IntegrationRegistry.Items(row)?.Fields ?? [] : [];
            // 新宣告的欄位：勾它，欄位就換過去。還沒裝、這次也不會裝的不說，但留快照——最後以實際結果為準
            bool? installs = row is { Installed: true } ? true : null;
            foreach (var f in target.Fields.Where(f => !own.Any(x => x.Module == f.Module && x.Code == f.Code)))
            {
                if (await ResolveAsync(rows, app, f.Module, f.Code, null, ct) is not { } now) continue;
                var s = await SnapshotAsync(now, f.Module, f.Code);
                if (installs ??= await WillInstallAsync(app, row, target, appList, ct)) Tell(target.Code, s, NameOf(target.Code));
            }
            // 新版拿掉的欄位，而它是目前的來源：勾它就退回另一個整合原本登記的那個欄位
            foreach (var gone in own.Where(x => !target.Fields.Any(f => f.Module == x.Module && f.Code == x.Code)))
            {
                if (await ResolveAsync(rows, app, gone.Module, gone.Code, null, ct) is not { } now || now.From.Code != target.Code
                    || await ResolveAsync(rows, app, gone.Module, gone.Code, target.Code, ct) is not { } next) continue;
                Tell(target.Code, await SnapshotAsync(now, gone.Module, gone.Code), NameOf(next.From.Code));
            }
        }
        return (items.Select(i => i.Section == "integrations" && impacts.FirstOrDefault(x => i.Id == $"integration:{x.Key}").Value is { } here
            ? i with { Impacts = [.. i.Impacts ?? [], .. here] } : i).ToList(), [.. before.Values]);
    }

    /// <summary>套用完成、調和都做完之後，每個欄位再解析一次：仍是原本欄位的（沒勾、沒裝起來）不列；讀的人只列真的由舊欄位改讀新欄位的。</summary>
    public async Task<List<UpgradeImpact>> CompletedAsync(IReadOnlyList<Snapshot> before, CancellationToken ct)
    {
        _loaded.Clear();
        if (before.Count == 0) return [];
        var (rows, appList) = (await apps.ListIntegrationsAsync(ct), await apps.ListAsync(ct));
        var done = new List<UpgradeImpact>();
        foreach (var s in before)
        {
            var app = appList.First(a => a.Id == s.AppId);
            if (await ResolveAsync(rows, app, s.Module, s.Code, null, ct) is not { } now || now.Field.Id == s.OldFieldId) continue;
            var followed = new List<IntegrationReconciler.WiredItem>();
            foreach (var r in s.Readers)
                if (await ReadsAsync(r, ct) is { } reads && reads.Contains(now.Field.Id) && !reads.Contains(s.OldFieldId)) followed.Add(r);
            done.AddRange(Impacts(s, IntegrationRegistry.Declaration(app, now.From.Code) is { } d ? Text(d.Name) : now.From.Code, followed));
        }
        return done;
    }

    private IEnumerable<UpgradeImpact> Impacts(Snapshot s, string to, IReadOnlyList<IntegrationReconciler.WiredItem> readers)
    {
        yield return new UpgradeImpact(UpgradeClassifier.ImpactFieldMoved, s.Count, $"{s.Label} ({s.From} → {to})");
        if (readers.Count > 0)
            yield return new UpgradeImpact(UpgradeClassifier.ImpactFieldsRewired, Detail: string.Join(messages.Get(locale.Current, MessageText.ListSeparator), readers.Select(r => r.Label)));
    }

    /// <summary>
    /// 這個應用程式的整合欄位符號此刻解析到哪個欄位、由哪個整合登記；同名取還在的、最後建立的，登記指到別的模組的不採用（同 <see cref="IntegrationWorld"/>）。
    /// <paramref name="without"/>：當作這個整合已經沒有登記它。
    /// </summary>
    private async Task<(AppIntegration From, Module Module, Field Field)?> ResolveAsync(
        IReadOnlyList<AppIntegration> rows, App app, string moduleCode, string code, string? without, CancellationToken ct)
    {
        var registered = rows.Where(r => r.AppId == app.Id && r.Installed && r.Code != without)
            .SelectMany(r => (IntegrationRegistry.Items(r)?.Fields ?? []).Where(x => x.Module == moduleCode && x.Code == code).Select(x => (Row: r, x.FieldId)));
        foreach (var (row, id) in registered.OrderByDescending(x => x.FieldId))
            if (await FieldAsync(id, ct) is var (module, field) && app.Modules.Any(m => m.Code == moduleCode && m.ModuleId == module.Id)) return (row, module, field);
        return null;
    }

    /// <summary>還沒安裝的新來源套用後會不會裝起來（全新的整合：內建的預設啟用，匯入的要管理員逐一啟用）；不會裝就不會換欄位。</summary>
    private async Task<bool> WillInstallAsync(App app, AppIntegration? row, AppIntegrationDecl decl, List<App> appList, CancellationToken ct) =>
        IntegrationReconciler.TemplatePartner(decl, appList) is null
        && (await integrations.CurrentTargetAsync(app, row ?? new AppIntegration { AppId = app.Id, Code = decl.Code, Enabled = app.Source == AppPackageSource.BuiltIn }, decl, appList, ct))
            .Target == IntegrationTarget.Install;

    /// <summary>所有已安裝的整合裡，現在讀舊欄位、會改讀新欄位的。</summary>
    private async Task<List<IntegrationReconciler.WiredItem>> ReadersAsync(
        App app, AppPackageData n, IReadOnlySet<string> applicable, IReadOnlyList<AppIntegration> rows, List<App> appList, string symbol, long oldFieldId, CancellationToken ct)
    {
        var found = new List<IntegrationReconciler.WiredItem>();
        foreach (var row in rows.Where(r => r.Installed))
        {
            var owner = appList.First(a => a.Id == row.AppId);
            if (IntegrationRegistry.Declaration(owner, row.Code) is not { } decl) continue;
            var next = row.AppId == app.Id && applicable.Contains($"integration:{row.Code}") ? n.Integrations.FirstOrDefault(d => d.Code == row.Code) : null;
            found.AddRange(await integrations.ReadersAsync(owner, row, decl, next, symbol, oldFieldId, appList, async id => (await FieldAsync(id, ct))?.Field, ct));
        }
        return found;
    }

    /// <summary>這個欄位或事件現在的設定引用了哪些欄位；已經不在回 null。</summary>
    private async Task<HashSet<long>?> ReadsAsync(IntegrationReconciler.WiredItem item, CancellationToken ct) => item.FieldId is { } id
        ? await FieldAsync(id, ct) is var (_, field) ? WiredFieldIds.Of(field.Config) : null
        : await events.GetByKeyAsync(item.EventKey!, ct) is { } e ? EventService.EffectReferences.Of(e, "").FieldIds : null;

    private async Task<(Module Module, Field Field)?> FieldAsync(long id, CancellationToken ct)
    {
        static Field? In(Module? m, long id) => m?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id);
        if (_loaded.Values.FirstOrDefault(m => In(m, id) is not null) is { } known) return (known, In(known, id)!);
        if (await modules.GetByFieldIdAsync(id, ct) is not { } holder) return null;
        var module = _loaded[holder.Id] = await modules.GetByIdAsync(holder.Id, includeChildren: true, ct);
        return In(module, id) is { } field ? (module!, field) : null;
    }

    private string Text(I18nText text) => text.Resolve(locale.Current);
}
