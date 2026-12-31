using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>
/// 整合入口守衛（設計 §5.8）：在事件選取之前，依「保存的整合宣告」（不是當下仍存在的事件）判斷這次寫入會不會觸發整合的項目，
/// 再依整合當下推導的狀態決定放行或 409，避免連動被靜默略過：關閉夥伴後取消已扣庫存的出貨、整合欄位被停用後新出貨照常出貨。
/// 沒有已安裝的整合時只多一次小查詢。
/// 整合的宣告或登記不可信（#578，<see cref="IntegrationRegistry.Read"/>）：可能觸發它的寫入一律 409，不看整合開沒開、夥伴在不在，分不出會漏掉什麼就不放行。
/// </summary>
public class IntegrationGuardStage(
    IWriteJournal journal, IAppRepository apps, IModuleRepository modules, IEventFactRepository facts, IntegrationReconciler reconciler,
    IEventRepository events) : IWriteStage
{
    public int Order => 7;

    public Task<ServiceResult?> RunAsync(CancellationToken ct) => CheckAsync(JournalView.Merge(journal.Entries), ct);

    /// <summary>
    /// 對一批（已合併的）寫入日誌做守衛判定。入口（第 0 輪）由管線呼叫；事件效果寫入的後續各輪由 <see cref="EventStage"/> 在處理該輪之前呼叫，
    /// 經事件連鎖改到的來源記錄同樣受守衛約束。
    /// </summary>
    public async Task<ServiceResult?> CheckAsync(IEnumerable<JournalEntry> merged, CancellationToken ct)
    {
        var entries = merged.Where(e => !e.Silent && !e.AfterDeleted).ToList();
        if (entries.Count == 0) return null;
        var rows = (await apps.ListIntegrationsAsync(ct)).Where(r => r.Installed).ToList();
        if (rows.Count == 0) return null;

        var appList = await apps.ListAsync(ct);
        foreach (var row in rows)
        {
            var owner = appList.First(a => a.Id == row.AppId);
            var (declared, items) = IntegrationRegistry.Read(owner, row);
            if (declared is not { } decl)
            {
                var sources = await PossibleSourcesAsync(owner, row, items, appList, ct);
                if (entries.Any(e => sources.Contains(e.ModuleId))) return ServiceResult.Conflict(IntegrationRegistry.Unreadable(owner, row));
                continue;
            }
            // 夥伴是範本：整合一律等待、不連動，擁有者的來源單據照常寫入（範本套件設計 §7.5「不進 Held」）
            if (IntegrationReconciler.TemplatePartner(decl, appList) is not null) continue;
            var (forward, reverse, linked, misplaced) = await TriggeredAsync(owner, items, decl, entries, appList, ct);
            if (!forward && !reverse) continue;
            if (items is null || misplaced) return ServiceResult.Conflict(IntegrationRegistry.Unreadable(owner, row));

            var (target, missing) = await reconciler.CurrentTargetAsync(owner, row, decl, appList, ct);
            // 宣告了 blockWhenSet：整合沒在運作而這次正向連動需要它時擋下，否則這筆單據過了、另一邊永遠漏記
            if (linked && target is IntegrationTarget.Disabled or IntegrationTarget.Suspended)
                return ServiceResult.Conflict(MessageRef.Of(MessageText.IntegrationOffWouldSkip, decl.Name));
            if (target == IntegrationTarget.Disabled)
            {
                if (reverse) return ServiceResult.Conflict(MessageRef.Of(MessageText.IntegrationUnlinked, decl.Name));
                continue;
            }
            // 上一次調和已判定被阻擋：不論夥伴在不在，正向反向都擋（連動可能壞了，不能靜默略過）
            if (row.Status == IntegrationStatus.Blocked)
                return ServiceResult.Conflict(MessageRef.Of(MessageText.IntegrationBlocked, decl.Name, row.Reason ?? ""));
            switch (target)
            {
                case IntegrationTarget.Suspended when reverse:
                    return ServiceResult.Conflict(MessageRef.Of(MessageText.IntegrationUnlinked, decl.Name));
                case IntegrationTarget.Held:
                    return ServiceResult.Conflict(MessageRef.Of(MessageText.IntegrationHeld, decl.Name, missing ?? ""));
                case IntegrationTarget.Run:
                    if (await reconciler.CheckIntegrityAsync(owner, row, decl, appList, ct) is { } problem)
                        return ServiceResult.Conflict(MessageRef.Of(MessageText.IntegrationBlocked, decl.Name, problem));
                    break;
            }
        }
        return null;
    }

    /// <summary>
    /// 宣告讀不出來時，哪些模組的寫入可能觸發這個整合：登記的、與套件原文裡這個整合宣告的事件都還在，就是它們的來源模組
    /// （登記可能剛好少了某個事件，不能只看登記）；登記也讀不出來、沒有原文可對照、或有事件不見了，就不知道來源是誰，所有積木包的模組都算。
    /// </summary>
    private async Task<HashSet<long>> PossibleSourcesAsync(App owner, AppIntegration row, IntegrationItems? items, List<App> appList, CancellationToken ct)
    {
        var sources = new HashSet<long>();
        var packaged = items is null ? null : await IntegrationIdentity.PackagedAsync(apps, owner, row.Code, ct);
        if (packaged is null) items = null;
        foreach (var key in items is null ? [] : items.Events.Union(packaged!.Events.Select(e => e.Code)))
        {
            if (await events.GetByKeyAsync(key, ct) is not { } ev) { items = null; break; }
            sources.Add(ev.SourceModuleId);
        }
        return items is not null ? sources : appList.SelectMany(a => a.Modules).Select(m => m.ModuleId).ToHashSet();
    }

    /// <summary>
    /// 這次寫入會觸發整合的哪些項目：正向（建立連動）與反向（沖銷，且這筆來源記錄確實已經連動過）。
    /// Linked：觸發正向項目的記錄裡，有宣告 blockWhenSet 的整合欄位帶值。
    /// <paramref name="registered"/> 是 null（登記讀不出來）時，靠整合欄位才判斷得了的一律當成會觸發；
    /// Misplaced：登記的欄位 id 指到別的模組（<see cref="IntegrationIdentity"/>），同樣當成讀不出來。
    /// </summary>
    private async Task<(bool Forward, bool Reverse, bool Linked, bool Misplaced)> TriggeredAsync(
        App owner, IntegrationItems? registered, AppIntegrationDecl decl, List<JournalEntry> entries, List<App> appList, CancellationToken ct)
    {
        // 事件來源：擁有者的模組代號，或夥伴觸發事件的夥伴符號（s2e §4.10，用夥伴的對照，只多一次對照查詢）
        (App App, string Code)? Origin(AppEvent e) =>
            AppPackageValidator.SplitPartner(e.Source) is { } sp
                ? decl.With.Any(w => w.Id == sp.App) && appList.FirstOrDefault(a => a.Key == sp.App) is { } partner ? (partner, sp.Remainder) : null
                : (owner, e.Source);
        long? ModuleIdOf(AppEvent e) => Origin(e) is { } o ? o.App.Modules.FirstOrDefault(m => m.Code == o.Code)?.ModuleId : null;

        // 絕大多數寫入跟這個整合無關：先看有沒有任何一筆落在事件的來源模組，沒有就不載入對照表
        var sourceModules = decl.Events.Select(ModuleIdOf).OfType<long>().ToHashSet();
        if (!entries.Any(x => sourceModules.Contains(x.ModuleId))) return (false, false, false, false);
        var misplaced = registered is not null && await IntegrationIdentity.FieldsMisplacedAsync(owner, registered, modules, ct);
        if (misplaced) registered = null;

        var bindingsOf = new Dictionary<long, AppBindings>();
        async Task<AppBindings> BindingsAsync(App app)
        {
            if (!bindingsOf.TryGetValue(app.Id, out var b)) bindingsOf[app.Id] = b = await apps.GetBindingsAsync(app.Id, ct);
            return b;
        }
        var items = registered ?? IntegrationItems.Empty;

        var forward = false;
        var reverse = false;
        var linked = false;
        var guarded = items.Fields.Where(f => decl.BlockWhenSet?.Contains($"{f.Module}.{f.Code}") == true).Select(f => $"f_{f.FieldId}").ToList();
        foreach (var e in decl.Events)
        {
            if (Origin(e) is not { } origin || ModuleIdOf(e) is not { } moduleId) continue;
            var bindings = await BindingsAsync(origin.App);
            var prefix = origin.App.Id == owner.Id ? "" : $"{origin.App.Key}/";
            long? Field(string name)
            {
                var local = prefix.Length > 0 && name.StartsWith(prefix, StringComparison.Ordinal) ? name[prefix.Length..] : name;
                return bindings.Fields.TryGetValue(local, out var id) ? id
                    : prefix.Length == 0 && local.Split('.') is [var m, var c] && items.Fields.FirstOrDefault(f => f.Module == m && f.Code == c) is { } item ? item.FieldId : null;
            }
            foreach (var entry in entries.Where(x => x.ModuleId == moduleId))
            {
                var module = await modules.GetByIdAsync(entry.ModuleId, includeChildren: true, ct);
                if (module is null) continue;
                var watch = e.Trigger.Watch?.Select(Field).ToList();
                var trigger = new EventTrigger(
                    e.Trigger.On,
                    e.Trigger.From?.Select(s => bindings.Options.GetValueOrDefault($"{origin.Code}.{s}")).ToList(),
                    e.Trigger.To is null ? null : bindings.Options.GetValueOrDefault($"{origin.Code}.{e.Trigger.To}"),
                    watch is null || watch.Any(w => w is null) ? null : watch.Select(w => w!.Value).ToList());
                var transient = new ModuleEvent { Key = e.Code, Definition = new EventDefinition(trigger, null, []) };
                var after = RecordValueProcessor.Parse(entry.AfterValues);
                var before = entry.BeforeValues is null || entry.Kind == JournalKind.Added ? null : RecordValueProcessor.Parse(entry.BeforeValues);
                if (!EventStage.Triggers(transient, module, before, after, entry.Kind)) continue;

                // 正向與反向分開累計：同一事件可以又沖銷又建立，沒得沖時建立的部分仍會漏
                if (e.Effects.Any(x => x.Kind != "reverse"))
                {
                    forward = true;
                    linked |= guarded.Any(key => HasValue(after.GetValueOrDefault(key)));
                }
                // 有 ofRecord（s2e §4.6）的沖銷查沖銷對象 R1（寫入後值）的事實，不查這筆記錄自己；R1 沒連動過就不算反向項目
                foreach (var fx in e.Effects.Where(x => x.Kind == "reverse"))
                {
                    var of = entry.RecordId;
                    if (fx.OfRecord is { } ofRecord)
                    {
                        if (Field(ofRecord) is not { } ofField)
                        {
                            reverse |= registered is null;
                            continue;
                        }
                        if (EventService.EffectApplier.ReferenceId(after.GetValueOrDefault($"f_{ofField}")) is not { } original) continue;
                        of = original;
                    }
                    if ((await facts.ListBySourceAsync(of, ct)).Any(f => f.EventKey == fx.OfEvent)) reverse = true;
                }
            }
        }
        return (forward, reverse, linked, misplaced);
    }

    private static bool HasValue(object? value) => value switch
    {
        null => false,
        string s => s.Length > 0,
        System.Text.Json.JsonElement e => e.ValueKind is not (System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined)
            && !(e.ValueKind == System.Text.Json.JsonValueKind.String && e.GetString()!.Length == 0),
        _ => true
    };
}
