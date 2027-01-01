using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.WorkflowService.Auto;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

// 整合事件：安裝段、來源狀態正規化、一致性比對與客戶政策保留。
public partial class IntegrationReconciler
{
    // ---- 事件（沖銷別人的排在後面）----
    private async Task<string?> EnsureEventsAsync(
        AppIntegrationDecl decl, IntegrationItems old, IntegrationWorld world, IntegrationItems created, bool allowCreate, CancellationToken ct)
    {
        foreach (var e in AppFlowInstaller.InDependencyOrder(decl.Events))
        {
            var used = new HashSet<string>();
            var (input, errors) = AppEffectsCodec.ToInput(e, world.Lookups(used));
            if (input is null) return $"unbound: 事件 {e.Code}：{string.Join("；", errors)}";
            if (world.InactiveSymbol(used) is { } inactive) return $"unbound: 事件 {e.Code} 用到已停用或不存在的 {inactive}";
            var (fitted, unfit) = await FitFromStatesAsync(input, e.Code, ct);
            if (fitted is null) return unfit;
            NoteSkipped(created, e.Code, input, fitted);
            input = WithNotify(fitted, Living(NotifyOf(fitted), world.LiveGroups));
            // 自動轉移驗證第 4 條（跨積木包，s2e §4.9）：事件以自動轉移的任一方向為觸發 → Blocked
            if (input.Definition.Trigger is { On: "transition" } tr
                && (await modules.GetByKeyAsync(input.SourceModuleKey, true, ct))?.Workflow is { } triggerFlow
                && triggerFlow.AutoTransitions.Any(a => AutoTransitionRules.TriggeredBy(a.From, a.To, tr.FromStates, tr.ToState)))
                return AutoConflict(e.Code, input.SourceModuleKey);
            var existing = await events.GetByKeyAsync(e.Code, ct);
            if (existing is null)
            {
                if (old.Events.Contains(e.Code) && !allowCreate) return Why(MessageText.IntegrationEventMissingRetry, e.Code);
                input = Restored(input, old, created, world.LiveGroups);
                var made = await sender.Send(new CreateEventRequest(input), ct);
                if (!made.IsSuccess) return $"事件 {e.Code}：{Describe(made)}";
            }
            else
            {
                if (!old.Events.Contains(e.Code)) return Why(MessageText.IntegrationEventCodeTaken, e.Code);
                if (!world.ModuleIds.TryGetValue(e.Source, out var sourceId) || EventConflicts(existing, input, sourceId, old))
                    return Why(MessageText.IntegrationEventChanged, e.Code);
                NoteNotify(created, e.Code, InstalledNotify(old, existing, NotifyOf(fitted), world.LiveGroups));
                KeepMark(old, created, e.Code, existing, world.LiveGroups);
                var kept = KeepNotifyGroups(KeepPolicies(input, existing), existing, world.LiveGroups);
                var written = WrittenNotify(old, existing, kept, input, world.LiveGroups);
                // 舊版刪群組時沒清的殘留（#544）：調和時順手清掉並登記，不等下次改寫事件
                if (existing.Definition.Amend is { NotifyGroupIds: { } notify } amend && !notify.All(world.LiveGroups.Contains))
                {
                    existing.Definition = existing.Definition with { Amend = amend with { NotifyGroupIds = NotifyOf(kept) } };
                    existing.StampModified(user.UserId, time.Now);
                    await uow.CommitAsync(ct);
                    NoteNotify(created, e.Code, written);
                }
                // 夥伴補回當初略過的來源狀態（D-52，審查 R9）：帶回事件，啟用開關照舊
                if (Serialize(existing.Definition.Trigger.FromStates) != Serialize(input.Definition.Trigger.FromStates))
                {
                    var widened = await sender.Send(new UpdateEventRequest(e.Code, kept with { Active = existing.Active }, FromPackage: true), ct);
                    if (!widened.IsSuccess) return $"事件 {e.Code}：{Describe(widened)}";
                    NoteNotify(created, e.Code, written);
                }
                if (!existing.Active && input.Active)
                {
                    var restoring = old.SuspendedActive?.Events.Contains(e.Code) == true;
                    // 啟用開關屬於客戶（activeIsPolicy，s2g4 D-45）：客戶停用的不判受阻、不打開；整合自己停用的照常還原
                    if (e.ActiveIsPolicy == true && !restoring) { created.Events.Add(e.Code); continue; }
                    // 只還原整合自己停用的；客戶停用的（不在 suspendedActive）要管理員 retry
                    if (!allowCreate && !restoring) return Why(MessageText.IntegrationEventDisabled, e.Code);
                    var enabled = await sender.Send(new UpdateEventRequest(e.Code, kept, FromPackage: true), ct);
                    if (!enabled.IsSuccess) return $"事件 {e.Code}：{Describe(enabled)}";
                    NoteNotify(created, e.Code, written);
                }
            }
            created.Events.Add(e.Code);
        }
        return null;
    }

    /// <summary>與自動轉移衝突（s2e §4.9 驗證第 3、4 條）：參數是整合項目代號與模組代號。</summary>
    /// <summary>
    /// 夥伴狀態機裡沒有的來源狀態（例：客戶的流程沒加上某個狀態）不可能轉出，從觸發條件略過不影響語意（s2g4）；
    /// 全部都不在才回解析不到。之後夥伴補上那個狀態，下一次調和就會帶回來。
    /// </summary>
    private async Task<(EventInput? Input, string? Unbound)> FitFromStatesAsync(EventInput input, string code, CancellationToken ct)
    {
        if (input.Definition.Trigger is not { On: "transition" or EventTrigger.ActionOn or EventTrigger.ScheduleOn, FromStates: { Count: > 0 } froms } tr
            || (await modules.GetByKeyAsync(input.SourceModuleKey, true, ct))?.Workflow is not { } flow) return (input, null);
        var kept = froms.Where(s => flow.States.Any(x => x.OptionId == s)).ToList();
        if (kept.Count == froms.Count) return (input, null);
        if (kept.Count == 0) return (null, $"unbound: 事件 {code} 的來源狀態都不在 {input.SourceModuleKey} 的狀態流程裡");
        return (input with { Definition = input.Definition with { Trigger = tr with { FromStates = kept } } }, null);
    }

    private static string AutoConflict(string code, string moduleKey) => MessageText.Get(null, MessageText.IntegrationAutoTransitionConflict, code, moduleKey);

    /// <summary>
    /// 定義不同就是衝突；例外是來源狀態（D-52，審查 R9；複審 N2 收窄）：現有事件的 fromStates 正好是宣告（已正規化）扣掉登記裡當初略過的狀態、
    /// 其餘相同，才算夥伴當時沒有那些狀態，不算客戶改過（調和會帶回）。客戶手動縮小的照樣是衝突。
    /// 通知對象不算在內（見 <see cref="WithoutPolicies"/>）。
    /// </summary>
    private static bool EventConflicts(ModuleEvent existing, EventInput input, long sourceModuleId, IntegrationItems items)
    {
        if (existing.SourceModuleId != sourceModuleId) return true;
        var have = existing.Definition;
        if (items.SkippedFromStates.TryGetValue(existing.Key, out var skipped) && skipped.Count > 0
            && have.Trigger.FromStates is { } narrowed && input.Definition.Trigger.FromStates is { } declared
            && narrowed.ToHashSet().SetEquals(declared.Where(s => !skipped.Contains(s))))
            have = have with { Trigger = have.Trigger with { FromStates = declared } };
        return Serialize(WithoutPolicies(have)) != Serialize(WithoutPolicies(input.Definition));
    }

    /// <summary>調和與改接用：通知對象保留現況、只拿掉已不存在的群組，拿完是空的也不替客戶補（#544，使用者裁決）；升級套用才照宣告補，見 <see cref="KeepNotify"/>。</summary>
    private static EventInput KeepNotifyGroups(EventInput input, ModuleEvent existing, IReadOnlySet<long> liveGroups) =>
        WithNotify(input, Living(existing.Definition.Amend?.NotifyGroupIds, liveGroups));

    /// <summary>正規化時從宣告的 fromStates 略過的狀態（複審 N2），記進整合登記。</summary>
    private static void NoteSkipped(IntegrationItems items, string code, EventInput declared, EventInput fitted)
    {
        var skipped = (declared.Definition.Trigger.FromStates ?? []).Except(fitted.Definition.Trigger.FromStates ?? []).ToList();
        if (skipped.Count > 0) items.SkippedFromStates[code] = skipped;
    }

    /// <summary>
    /// 客戶的業務政策（s2g4，鐵則 2；同超轉容許 D-08）：佔用效果的 onShort、檢查的等級、排程觸發的時間在設計器可改，變更調和的通知群組會隨群組對應與刪群組改變，比對宣告時不算定義衝突，
    /// 照宣告覆寫時保留現值。
    /// </summary>
    private static EventDefinition WithoutPolicies(EventDefinition d) => d with
    {
        Trigger = d.Trigger with { At = null },
        Effects = d.Effects.Select(fx => fx with { OnShort = null }).ToList(),
        // 通知群組是通知對象（鐵則 2）；調整積木包的群組對應後，宣告解析出來的群組也會和安裝時不同（v4，#385）
        Amend = d.Amend is { } amend ? amend with { NotifyGroupIds = null } : null
    };

    // ---- 變更調和的通知群組（v4，#385）：null（沒宣告通知）與空的同樣是「不通知任何人」，差別在空的會讓變更歷程提示沒有通知對象 ----

    private static List<long>? NotifyOf(EventInput input) => input.Definition.Amend?.NotifyGroupIds;

    private static bool SameGroups(IReadOnlyCollection<long>? a, IReadOnlyCollection<long>? b) => (a ?? []).ToHashSet().SetEquals(b ?? []);

    /// <summary>要不要寫回事件：沒有宣告（null）與空清單不同（#586）。</summary>
    private static bool SameNotify(IReadOnlyCollection<long>? a, IReadOnlyCollection<long>? b) => (a is null) == (b is null) && SameGroups(a, b);

    /// <summary>有調和模式（amend.Mode）的宣告不能帶通知群組，不寫。</summary>
    private static EventInput WithNotify(EventInput input, List<long>? groups) =>
        input.Definition.Amend is { Mode: null } amend ? input with { Definition = input.Definition with { Amend = amend with { NotifyGroupIds = groups } } } : input;

    /// <summary>濾掉已刪除的群組：存檔會擋不存在的群組，不能讓它卡住調和與升級。</summary>
    private static List<long>? Living(List<long>? groups, IReadOnlySet<long> living) => groups?.Where(living.Contains).ToList();

    /// <summary>
    /// 升級套用時保留事件現在的通知群組，包含管理員清空的；已刪除的群組拿掉。
    /// 現值只剩已刪除的群組（舊版刪群組沒清的殘留）才改用宣告目前對應的群組；現在刪群組會先確認並清成空的，空的就維持不通知。
    /// </summary>
    private static EventInput KeepNotify(EventInput input, ModuleEvent existing, IReadOnlySet<long> living)
    {
        var mine = existing.Definition.Amend?.NotifyGroupIds;
        var kept = Living(mine, living);
        return mine is { Count: > 0 } && kept is { Count: 0 } ? input : WithNotify(input, kept);
    }

    private static void NoteNotify(IntegrationItems items, string code, List<long>? groups)
    {
        if (groups is not null) items.NotifyGroups[code] = groups;
    }

    /// <summary>
    /// 客戶指定的通知群組（#586），扣掉已刪除的；沒有標記回 null。事件還在就以它的現值為準（標記之後又在設計器改過），
    /// 事件被刪掉，或這一版的事件沒有通知設定，才用登記的。
    /// </summary>
    private static List<long>? CustomersNotify(IntegrationItems items, string code, ModuleEvent? existing, IReadOnlySet<long> living) =>
        !items.NotifyEdited.TryGetValue(code, out var chosen) ? null
            : Living(existing?.Definition.Amend is { Mode: null } amend ? amend.NotifyGroupIds ?? [] : chosen, living);

    /// <summary>「客戶改過通知群組」的標記跟著事件走（#586）；事件不在了（<paramref name="existing"/> 是 null）就沿用登記的群組。</summary>
    private static void KeepMark(IntegrationItems from, IntegrationItems to, string code, ModuleEvent? existing, IReadOnlySet<long> living)
    {
        if (CustomersNotify(from, code, existing, living) is { } mine) to.NotifyEdited[code] = mine;
    }

    /// <summary>
    /// 事件要新建或補建時的通知群組，並登記：客戶指定過的照登記還原（空的就維持不通知，不改回宣告的），整合上次寫的群組也沿用；沒有標記的照宣告。
    /// </summary>
    private static EventInput Restored(EventInput input, IntegrationItems old, IntegrationItems to, IReadOnlySet<long> living)
    {
        if (CustomersNotify(old, input.Key, null, living) is not { } mine)
        {
            NoteNotify(to, input.Key, NotifyOf(input));
            return input;
        }
        KeepMark(old, to, input.Key, null, living);
        NoteNotify(to, input.Key, old.NotifyGroups.GetValueOrDefault(input.Key));
        return WithNotify(input, mine);
    }

    /// <summary>宣告通知的套件群組照目前的對應解析成權限群組；沒對應、已刪除的不算。</summary>
    internal static List<long> DeclaredNotify(AppEvent declared, IReadOnlyDictionary<string, long?> map, IReadOnlySet<long> living) =>
        (declared.Amend?.Notify?.Groups ?? []).Select(c => map.GetValueOrDefault(c)).OfType<long>().Where(living.Contains).Distinct().ToList();

    /// <summary>
    /// 整合上次寫進這個事件的通知群組。沒有登記的舊資料：現值扣掉已刪除的群組後等於宣告（依目前的群組對應）才認定沒改過；認不出來回 null。
    /// </summary>
    private static List<long>? InstalledNotify(IntegrationItems items, ModuleEvent existing, List<long>? declared, IReadOnlySet<long> living) =>
        items.NotifyGroups.TryGetValue(existing.Key, out var noted) ? noted
            : SameGroups(Living(existing.Definition.Amend?.NotifyGroupIds, living), declared) ? declared ?? [] : null;

    /// <summary>
    /// 調整積木包的群組對應之前，替沒有登記的舊資料補記整合裝進事件的通知群組（#584）：一律記宣告照**舊對應**解析的群組，現值不同也記（那就是客戶改過）。
    /// 對應一改就再也推不回來：不記的話，客戶沒改的會誤判成衝突，客戶改的值剛好等於新對應時又會誤判成沒改過而被蓋掉。已經有登記的不動；呼叫端負責提交。
    /// 靜態、由呼叫端帶整合清單：群組對應的預覽是讀取入口，不能為了這一步注入走得到記錄 repository 的調和服務（vg1 設計 §6）。
    /// </summary>
    /// <param name="rows">全部整合列（追蹤中）。</param>
    /// <param name="map">調整之前的群組對應。</param>
    public static void NoteNotifyBeforeRemap(IEnumerable<AppIntegration> rows, App app, IReadOnlyDictionary<string, long?> map, IReadOnlySet<long> living)
    {
        foreach (var row in rows.Where(r => r.AppId == app.Id && r.Installed))
        {
            // 登記或宣告損壞：讀不出來就不補，照原樣留給調和與升級判斷
            if (IntegrationRegistry.Items(row) is not { } items || IntegrationRegistry.Declaration(app, row.Code) is not { } decl) continue;
            var noted = false;
            foreach (var e in decl.Events.Where(e => e.Amend?.Notify is not null && items.Events.Contains(e.Code) && !items.NotifyGroups.ContainsKey(e.Code)))
            {
                NoteNotify(items, e.Code, DeclaredNotify(e, map, living));
                noted = true;
            }
            if (noted) IntegrationRegistry.Save(row, items);
        }
    }

    /// <summary>寫回事件之後要登記的群組：寫的是宣告的對應就登記它；保留客戶改過的值時登記不變。</summary>
    private static List<long>? WrittenNotify(IntegrationItems items, ModuleEvent existing, EventInput written, EventInput declared, IReadOnlySet<long> living) =>
        SameGroups(NotifyOf(written), NotifyOf(declared)) ? NotifyOf(declared) : InstalledNotify(items, existing, NotifyOf(declared), living);

    /// <summary>升級時事件的通知群組用誰的：新宣告的、客戶指定的（有標記）、事件現在的；兩邊都改過是衝突。</summary>
    private enum NotifyChoice { Declared, Customers, Current, Conflict }

    /// <summary>
    /// 升級時的通知群組三方判斷（v4 修正輪主控裁決 5）：新舊宣告的代號沒變，保留現值；變了而客戶沒改過，用新宣告的；兩邊都改過是衝突。
    /// 只看代號、標記與登記的群組，不看新宣告解析成什麼：在解析之前就能判斷，新版事件引用這次才新增的欄位時，預覽也看得出衝突，試走與套用的結果才會一樣。
    /// 都先扣掉已刪除的群組：刪群組會順手從事件拿掉（#544），不算客戶改過。
    /// 客戶在「調整通知群組」改過的有標記（#586），一律保留他的：代號變了才是衝突；新版沒有宣告通知、舊版本來就沒有、或舊宣告讀不出來（不擋恢復，#578）都沒有兩邊都改的問題。
    /// 沒有標記的，新版沒有宣告通知就是不通知，不論舊宣告有沒有、讀不讀得出來：留著的話詳細頁不列、沒有地方調整。宣告了但沒有群組（空清單）和沒有宣告是兩回事。
    /// </summary>
    /// <param name="previous">原本的宣告；整份讀不出來是 null。</param>
    /// <param name="mapped">升級前的群組對應。</param>
    private static NotifyChoice ChooseNotify(AppEvent declared, AppEvent? previous, ModuleEvent? existing, IntegrationItems old,
        IReadOnlyDictionary<string, long> mapped, IReadOnlySet<long> living)
    {
        static HashSet<string> Codes(AppEvent? e) => (e?.Amend?.Notify?.Groups ?? []).ToHashSet(StringComparer.Ordinal);
        var same = Codes(declared).SetEquals(Codes(previous));
        if (old.NotifyEdited.ContainsKey(declared.Code))
            return same || declared.Amend?.Notify is null || previous?.Amend?.Notify is null ? NotifyChoice.Customers : NotifyChoice.Conflict;
        if (existing is null || declared.Amend?.Notify is null) return NotifyChoice.Declared;
        // 新版才宣告、而且是空清單：事件現在也沒有通知設定，就寫成空清單
        if (same) return previous?.Amend?.Notify is null && existing.Definition.Amend?.NotifyGroupIds is null ? NotifyChoice.Declared : NotifyChoice.Current;
        var before = Codes(previous).Where(mapped.ContainsKey).Select(c => mapped[c]).ToList();
        return InstalledNotify(old, existing, before, living) is { } installed
            && SameGroups(Living(existing.Definition.Amend?.NotifyGroupIds, living), Living(installed, living)) ? NotifyChoice.Declared : NotifyChoice.Conflict;
    }

    /// <summary>
    /// 升級預覽的權杖（#586）：這次更新改了通知宣告、或事件已經不在而要照宣告補建的，現在通知誰、客戶指定了誰，以及宣告的代號各自解析成什麼。
    /// 前兩項決定保留、照新版還是衝突；最後一項決定通知既有的群組還是建一個新的。預覽之後變了就要重新預覽；
    /// 事件還在而通知宣告沒有變的不列，客戶怎麼調整都保留，不必讓預覽過期。
    /// </summary>
    /// <param name="resolve">套件群組代號這次會怎麼用：既有的群組、要新建、略過、對應已失效，四種寫法不同。</param>
    public async Task<List<string>> NotifyTokenPartsAsync(App owner, IReadOnlyCollection<AppIntegrationDecl> decls, Func<string, string> resolve, CancellationToken ct)
    {
        static string List(IEnumerable<long>? groups) => groups is null ? "-" : $"[{string.Join(",", groups.Order())}]";
        var parts = new List<string>();
        if (decls.Count == 0) return parts;
        var rows = (await apps.ListIntegrationsAsync(ct)).Where(r => r.AppId == owner.Id).ToDictionary(r => r.Code, StringComparer.Ordinal);
        var living = (await Permissions.ListGroupsAsync(ct)).Select(g => g.Id).ToHashSet();
        foreach (var decl in decls.OrderBy(d => d.Code, StringComparer.Ordinal))
        {
            // 還沒安裝的沒有事件可比，只看宣告的代號：勾了就會替它建群組
            var items = rows.GetValueOrDefault(decl.Code) is { Installed: true } row ? IntegrationRegistry.Items(row) : null;
            var before = IntegrationRegistry.Declaration(owner, decl.Code)?.Events.ToDictionary(e => e.Code, StringComparer.Ordinal) ?? [];
            foreach (var e in decl.Events.OrderBy(e => e.Code, StringComparer.Ordinal))
            {
                var (next, old) = (e.Amend?.Notify?.Groups, before.GetValueOrDefault(e.Code)?.Amend?.Notify?.Groups);
                var same = before.ContainsKey(e.Code) && (next is null) == (old is null) && (next ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(old ?? []);
                var existing = items?.Events.Contains(e.Code) == true ? await events.GetByKeyAsync(e.Code, ct) : null;
                if (same && (items is null || existing is not null)) continue;
                var codes = next is null ? "-" : string.Join(",", next.Distinct().Order(StringComparer.Ordinal).Select(c => $"{c}={resolve(c)}"));
                parts.Add($"notify:{decl.Code}:{e.Code}:{(existing is null ? "x" : List(Living(existing.Definition.Amend?.NotifyGroupIds, living)))}:"
                    + $"{List(items is null ? null : CustomersNotify(items, e.Code, existing, living))}:{codes}");
            }
        }
        return parts;
    }

    internal static EventInput KeepPolicies(EventInput input, ModuleEvent existing) => input with
    {
        Definition = input.Definition with
        {
            // 排程時間（s2g4 C-10）也是客戶的政策
            Trigger = existing.Definition.Trigger.At is { } at && input.Definition.Trigger.On == existing.Definition.Trigger.On
                ? input.Definition.Trigger with { At = at } : input.Definition.Trigger,
            Effects = input.Definition.Effects.Select(fx => existing.Definition.Effects.FirstOrDefault(x => x.Code == fx.Code && x.Kind == fx.Kind) is { } old
                ? fx with { OnShort = old.OnShort } : fx).ToList()
        }
    };

    /// <summary>整合事件的啟用開關屬於客戶（格式 21 activeIsPolicy，s2g4 D-45）。</summary>
    private static bool ActiveIsPolicy(AppIntegrationDecl decl, string code) => decl.Events.FirstOrDefault(x => x.Code == code)?.ActiveIsPolicy == true;
}
