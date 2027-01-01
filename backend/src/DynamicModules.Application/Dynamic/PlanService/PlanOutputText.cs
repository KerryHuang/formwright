using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>執行紀錄產生的單據，讀者看得到而且還在的（「產生的單據」清單，點得過去）。</summary>
public sealed record PlanOutputLink(string ModuleKey, string ModuleName, long RecordId, string Title);

/// <summary>
/// 產出單號依讀者對那張單據的權限組字（s4p 設計 §8.3，U-47）：讀得到目標模組、單據在範圍內、看得到標題才顯示單號，
/// 其餘顯示「（無權限）」；一格好幾張時逐張判斷，看不到的只算張數。列表、單筆、明細、匯出、列印、MCP 都走這裡。
/// 匯出與列印時那張單據還要在列印匯出的範圍內，判準同參照標題（<see cref="IRecordGate.OpenReferencedAsync(Module, bool, bool, CancellationToken)"/>）。
/// </summary>
public class PlanOutputText(
    IPlanRepository plans, IModuleRepository modules, IRecordGate gate, IMessageCatalog messages,
    RequestLocale requestLocale, ICurrentUser user, ISystemIdentity system, IRequestChannel channel)
{
    /// <summary>
    /// 誰、從哪個通道、為了什麼用途看哪個模組。單筆回應會分表頭、明細、清單組好幾次，共用才不重複授權；
    /// 同一個 scope 可能換操作者或先讀後匯出，鍵少一項就會拿到別人的結果。
    /// </summary>
    private readonly record struct Purpose(string UserId, bool System, RequestChannel Channel, bool ForExport, long ModuleId);

    private readonly Dictionary<Purpose, IModuleView?> _targets = [];

    /// <summary>每筆紀錄（表頭或結果明細）的產出單號文字，鍵是記錄 Id → 欄位鍵；不是執行紀錄、或讀者本來就看不到這一欄時是空的。</summary>
    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, string>>> ForAsync(
        Module module, EffectivePermissions perms, IReadOnlyCollection<Record> rows, CancellationToken ct, LocaleContext? locale = null)
    {
        if (module.PlanKey is null || perms.ComposedFieldIds.Count == 0) return new Dictionary<long, IReadOnlyDictionary<string, string>>();
        var parent = ModuleRelations.DetailFieldOf(module);
        return await ComposeAsync(module, perms, rows.Select(r =>
        {
            var values = RecordValueProcessor.Parse(r.ValuesJson);
            return new Row(r.Id, parent is null ? r.Id : PlanJson.RefId(values.GetValueOrDefault(parent.Key)), f => !PlanRunGuard.IsEmpty(values.GetValueOrDefault(f.Key)));
        }), false, ct, locale);
    }

    /// <summary>同上，記錄來自讀者關卡的 <paramref name="view"/>。</summary>
    /// <param name="forExport">匯出與列印要傳 true；畫面與 MCP 是 false。</param>
    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, string>>> ForAsync(
        IModuleView view, IReadOnlyCollection<VisibleRecord> rows, bool forExport, CancellationToken ct, LocaleContext? locale = null) =>
        rows.Count == 0 || view.Module.PlanKey is null ? new Dictionary<long, IReadOnlyDictionary<string, string>>()
            : await ComposeAsync(view.Module, rows.First().Perms,
                rows.Select(r => new Row(r.Id, ModuleRelations.IsDetail(view.Module) ? r.ParentId : r.Id, r.HasComposed)), forExport, ct, locale);

    private sealed record Row(long Id, long? RunId, Func<Field, bool> Has);

    private async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, string>>> ComposeAsync(
        Module module, EffectivePermissions perms, IEnumerable<Row> rows, bool forExport, CancellationToken ct, LocaleContext? locale)
    {
        var result = new Dictionary<long, IReadOnlyDictionary<string, string>>();
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => perms.ComposedFieldIds.Contains(f.Id)).ToList();
        var parent = ModuleRelations.DetailFieldOf(module);
        var parsed = rows.Where(r => fields.Any(r.Has)).ToList();
        if (parsed.Count == 0) return result;
        var outputs = await plans.ListByRunsAsync(parsed.Select(r => r.RunId).OfType<long>().ToHashSet(), ct);
        var (visible, _) = await VisibleAsync(outputs, forExport, ct);
        var byRow = parent is null ? outputs.ToLookup(o => o.RunRecordId)
            : outputs.SelectMany(o => (JsonSerializer.Deserialize<List<long>>(o.RunLineIdsJson) ?? []).Select(id => (Line: id, Output: o))).ToLookup(x => x.Line, x => x.Output);
        foreach (var row in parsed)
        {
            var text = Compose(byRow[row.Id].ToList(), visible, locale ?? requestLocale.Current);
            result[row.Id] = fields.Where(row.Has).ToDictionary(f => f.Key, _ => text);
        }
        return result;
    }

    /// <summary>把組好的字放進回應的值；一般模組原樣回傳。</summary>
    public async Task<IReadOnlyList<DynamicRecordResponse>> ApplyAsync(
        Module module, EffectivePermissions perms, IReadOnlyCollection<Record> rows, IReadOnlyList<DynamicRecordResponse> responses, CancellationToken ct, LocaleContext? locale = null)
    {
        var texts = await ForAsync(module, perms, rows, ct, locale);
        if (texts.Count == 0) return responses;
        return responses.Select(r => texts.TryGetValue(r.Id, out var t) ? r with { Values = Merge(r.Values, t) } : r).ToList();
    }

    private static Dictionary<string, JsonElement?> Merge(IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, string> texts)
    {
        var copy = new Dictionary<string, JsonElement?>(values);
        foreach (var (key, text) in texts) copy[key] = JsonSerializer.SerializeToElement(text);
        return copy;
    }

    /// <summary>匯出、列印用：組字欄位的原值一律拿掉，有組好的字才放回去；一般模組原樣回傳。</summary>
    public static Dictionary<string, JsonElement?> Visible(
        Dictionary<string, JsonElement?> values, Module module, EffectivePermissions perms, IReadOnlyDictionary<string, string>? texts)
    {
        if (perms.ComposedFieldIds.Count == 0) return values;
        foreach (var f in module.Blocks.SelectMany(b => b.Fields).Where(f => perms.ComposedFieldIds.Contains(f.Id))) values.Remove(f.Key);
        return texts is null ? values : Merge(values, texts);
    }

    /// <summary>這次執行產生、還在而且讀者看得到的單據；不是執行紀錄表頭回 null。</summary>
    public async Task<IReadOnlyList<PlanOutputLink>?> LinksAsync(Module module, EffectivePermissions perms, long runId, CancellationToken ct, LocaleContext? locale = null)
    {
        if (module.PlanKey is null || ModuleRelations.IsDetail(module) || perms.ComposedFieldIds.Count == 0) return null;
        var outputs = await plans.ListByRunsAsync([runId], ct);
        var (visible, targets) = await VisibleAsync(outputs, false, ct);
        var live = new HashSet<long>();
        foreach (var group in outputs.Where(o => visible.Contains(o.OutputRecordId)).GroupBy(o => o.OutputModuleId))
            live.UnionWith(await targets[group.Key].InScopeIdsAsync(group.Select(o => o.OutputRecordId).ToList(), ct));
        return outputs.Where(o => live.Contains(o.OutputRecordId))
            .Select(o => new PlanOutputLink(targets[o.OutputModuleId].Module.Key, targets[o.OutputModuleId].Module.NameI18n.Resolve(locale ?? requestLocale.Current), o.OutputRecordId, o.Title)).ToList();
    }

    private string Compose(IReadOnlyList<PlanOutput> outputs, IReadOnlySet<long> visible, LocaleContext locale)
    {
        var shown = outputs.Where(o => visible.Contains(o.OutputRecordId)).Select(o => o.Title).ToList();
        if (shown.Count == 0) return messages.Get(locale, MessageText.PlanOutputRestricted);
        var text = string.Join(messages.Get(locale, MessageText.ListSeparator), shown);
        return shown.Count == outputs.Count ? text : MessageRef.Of(MessageText.PlanOutputPartial, text, outputs.Count - shown.Count).Resolve(messages, locale);
    }

    /// <summary>
    /// 讀者看得到單號的產出。全部範圍讀取的人連刪掉的也看得到當時的單號；其他人要那張單據還在、而且在他的範圍內（刪掉的無法判斷是不是他的）。
    /// </summary>
    private async Task<(HashSet<long> Ids, Dictionary<long, IModuleView> Targets)> VisibleAsync(IReadOnlyList<PlanOutput> outputs, bool forExport, CancellationToken ct)
    {
        var result = new HashSet<long>();
        var targets = new Dictionary<long, IModuleView>();
        foreach (var group in outputs.GroupBy(o => o.OutputModuleId))
        {
            var key = new Purpose(user.UserId, system.Active, channel.Channel, forExport, group.Key);
            if (!_targets.TryGetValue(key, out var target)) _targets[key] = target = await TargetAsync(group.Key, forExport, ct);
            if (target is null) continue;
            targets[group.Key] = target;
            var ids = group.Select(o => o.OutputRecordId).ToList();
            result.UnionWith(target.Unrestricted ? ids : await target.InScopeIdsAsync(ids, ct));
        }
        return (result, targets);
    }

    private async Task<IModuleView?> TargetAsync(long moduleId, bool forExport, CancellationToken ct) =>
        await modules.GetByIdAsync(moduleId, includeChildren: true, ct) is { } module && await gate.OpenReferencedAsync(module, lineTrace: false, forExport, ct) is { TitleVisible: true } view ? view : null;
}
