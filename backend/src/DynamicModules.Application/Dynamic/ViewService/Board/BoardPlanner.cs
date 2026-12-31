using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.ViewService.Data;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Views;

namespace DynamicModules.Application.Dynamic.ViewService.Board;

/// <summary>看板的來源：存好的檢視（ViewId）或未存的臨時設定（Config＋Filter＋Sort），二擇一；Q 是關鍵字，兩種都可帶。</summary>
/// <param name="MineOnly">「只看我負責的」：兩種來源都可帶，只會再縮小範圍；用存好的檢視時和檢視的設定取聯集（任一邊開就開）。</param>
/// <param name="Approval">簽核系統篩選（pending／none），語意與驗證同清單（<see cref="RecordQueryBuilder"/>）；不屬於存好的檢視，兩種來源都可帶，只會再縮小範圍。</param>
public sealed record BoardSource(
    string ModuleKey, long? ViewId, JsonElement? Config, JsonElement? Filter, List<ViewSort>? Sort, string? Q, bool MineOnly = false, string? Approval = null);

/// <summary>
/// 記錄看板的共用規劃（階段 5 設計 §6.3～§6.5）：解析來源與權限、在資料庫端算每欄筆數、決定有哪些欄與能不能放下。
/// 權限一律 fail closed：讀不到權限回守衛的拒絕；卡片值與清單同一套解析（欄位權限、金額遮罩、資料範圍、參照標題）。
/// </summary>
public sealed class BoardPlanner(
    IModuleRepository modules, IRecordGate gate, IRecordReadSnapshot snapshot, IListViewRepository views, FieldTypeRegistry registry, IBusinessTime time,
    IDynamicAccessGuard guard, ReferenceResolver resolver, IAccountRepository accounts, IPolicyReader policies, WorkflowEnforcer workflow,
    ICurrentUser user, IMessageCatalog messages, RequestLocale locale, ConditionViewerSource viewers, ScaleFromResolver scales)
{
    public const string NoneKey = "none", OtherKey = "other";
    public const string KindValue = "value", KindNone = "none", KindOther = "other";
    private const string UserPrefix = "user:", RefPrefix = "ref:";
    public const string SourceBoth = "viewId 與 config 只能擇一";
    public const string SourceNone = "要指定 viewId 或 config";
    public const string ViewNotBoard = "這個檢視不是看板";
    public const string ViewSourceWithFilter = "用存好的檢視時，篩選與排序以檢視為準，不能另外帶";

    public sealed record Column(
        string Key, string Kind, string? Title, string? TitleState, string? Color, JsonElement? Value, bool Inactive, int Total,
        ConditionNode Condition, bool Droppable, string? Reason, string? Message);

    public sealed record Plan(
        IModuleView View, EffectivePermissions Perms, EffectivePermissions? EditPerms, RecordBoardConfig Config, Field GroupBy,
        RecordQuery Query, int PageSize, IReadOnlyList<Column> Columns, IReadOnlyList<BoardTransition>? Transitions,
        bool Truncated, int MaxColumns, bool CanEdit)
    {
        public Module Module => View.Module;
    }

    public async Task<(Plan? Plan, ServiceResult? Failure)> PlanAsync(BoardSource source, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(source.ModuleKey, includeChildren: true, ct);
        if (!module.IsReadable() || ModuleRelations.IsDetail(module)) return (null, ServiceResult.NotFound(RecordMapper.ModuleNotFound));
        var access = await guard.AuthorizeAsync(module, PermissionAction.Read, ct);
        if (access.Permissions is not { } perms) return (null, access.Denied!);

        var hasConfig = source.Config is { ValueKind: not JsonValueKind.Null };
        if (source.ViewId is not null && hasConfig) return (null, ServiceResult.Invalid("viewId", SourceBoth));
        if (source.ViewId is null && !hasConfig) return (null, ServiceResult.Invalid("viewId", SourceNone));

        RecordBoardConfig config;
        string? filterText;
        var mineOnly = source.MineOnly;
        List<ViewSort> sort;
        if (source.ViewId is { } viewId)
        {
            if (source.Filter is { ValueKind: not JsonValueKind.Null } || source.Sort is { Count: > 0 })
                return (null, ServiceResult.Invalid("filter", ViewSourceWithFilter));
            var view = await views.GetAsync(viewId, ct);
            if (view is null || view.ModuleId != module.Id || !ViewReadAccess.OwnedOrShared(view, user.UserId))
                return (null, ServiceResult.NotFound(ViewRules.ViewNotFound));
            if (view.Display != ViewDisplay.Board) return (null, ServiceResult.Invalid("viewId", ViewNotBoard));
            // 和清單一樣：失效、看不到的卡片欄位與篩選、排序條件先剔除，再用剩下的
            var shown = view.ToResponse(module, user.UserId, perms);
            if (shown.Config is not { } cleaned || RecordBoardConfig.Parse(cleaned).Config is not { } c)
                return (null, ServiceResult.Invalid("Config", messages.Get(locale.Current, MessageText.BoardGroupByInvalid)));
            config = c;
            filterText = shown.Filter?.GetRawText();
            sort = shown.Sort;
            mineOnly |= view.MineOnly;
        }
        else
        {
            var (errors, json) = BoardRules.Check(module, ViewDisplay.Board, source.Config, perms.CanSee, messages, locale.Current);
            if (errors.Count > 0) return (null, ServiceResult.Invalid(errors));
            config = RecordBoardConfig.Read(json)!;
            filterText = source.Filter is { ValueKind: not JsonValueKind.Null } f ? f.GetRawText() : null;
            sort = source.Sort ?? [];
        }

        var fields = module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        // 分欄欄位失效或看不到：不能分欄（看不到的欄位不能拿來分組，否則欄名就洩漏了值）
        if (!fields.TryGetValue(config.GroupBy, out var groupBy) || !BoardRules.CanGroupBy(groupBy) || !perms.CanSee(groupBy))
            return (null, ServiceResult.Invalid("Config", messages.Get(locale.Current, MessageText.BoardGroupByInvalid)));

        var sortErrors = new Dictionary<string, string[]>();
        var sortKeys = new List<string>();
        foreach (var s in sort)
            if (fields.TryGetValue(s.Field, out var sf)) sortKeys.Add(sf.Key);
            else sortErrors["Sort"] = [$"欄位 {s.Field} 不存在或未開放排序"];
        if (sortErrors.Count > 0) return (null, ServiceResult.Invalid(sortErrors));

        var pageSize = await policies.IntAsync(PolicyCatalog.ViewBoardPageSize, null, ct);
        var maxColumns = await policies.IntAsync(PolicyCatalog.ViewBoardMaxColumns, null, ct);
        var queryErrors = new Dictionary<string, string[]>();
        var query = await RecordQueryBuilder.BuildAsync(modules, registry, module, perms, filterText, sortKeys,
            sort.Select(s => s.Order).ToList(), source.Q, source.Approval, time.Today, 1, pageSize, queryErrors, ct,
            viewer: await viewers.GetAsync(ct), mineOnly: mineOnly);
        if (query is null) return (null, ServiceResult.Invalid(queryErrors));

        var edit = await guard.AuthorizeAsync(module, PermissionAction.Edit, ct);
        var editPerms = edit.Permissions is { } ep && ep.Can(PermissionAction.Edit) ? ep : null;
        // 分欄欄位能不能寫用一般修改的同一個判斷（權限、欄位唯讀、計算欄位）；不可寫的輸入一般修改會直接忽略，看板不能假裝移成功
        var canEdit = module.IsWritable() && editPerms is not null && !editPerms.Frozen.ContainsKey(groupBy.Id)
            && RecordValueProcessor.WritablePredicate(module, null, editPerms, registry, new HashSet<string>(), time.Today)(groupBy);

        var visible = gate.With(module, perms);
        var counts = await visible.GroupCountAsync(query, groupBy, ct);
        var countOf = counts.Where(c => c.Key is not null).GroupBy(c => c.Key!).ToDictionary(g => g.Key, g => g.Sum(x => x.Count), StringComparer.Ordinal);
        var empty = counts.Where(c => c.Key is null).Sum(c => c.Count);

        var wf = module.Workflow is { } w && w.StatusFieldId == groupBy.Id ? w : null;
        IReadOnlyList<BoardTransition>? transitions = null;
        if (wf is not null)
            transitions = await TransitionsAsync(module, wf, groupBy, editPerms, canEdit, ct);

        var candidates = groupBy.Type switch
        {
            FieldType.Enum => EnumColumns(groupBy, wf, perms, countOf),
            FieldType.User => await UserColumnsAsync(countOf, config, ct),
            _ => await ReferenceColumnsAsync(module, groupBy, perms, countOf, config, ct),
        };
        if (config.HidesEmpty) candidates = candidates.Where(c => c.Total > 0).ToList();
        var truncated = candidates.Count > maxColumns;
        var shownValues = candidates.Take(maxColumns).ToList();
        var shownKeys = shownValues.Select(c => c.RawKey).ToHashSet(StringComparer.Ordinal);
        var otherTotal = countOf.Where(kv => !shownKeys.Contains(kv.Key)).Sum(kv => kv.Value);

        var columns = new List<Column>();
        var noneTotal = empty;
        var required = groupBy.Config.Required || wf is not null;
        if (!(wf is not null && noneTotal == 0) && !(config.HidesEmpty && noneTotal == 0))
            columns.Add(new Column(NoneKey, KindNone, null, null, null, null, false, noneTotal,
                new FieldCondition(groupBy, FilterOperator.IsEmpty, [], null),
                canEdit && !required, !canEdit ? BoardReasons.ReadOnly : required ? BoardReasons.Required : null, null));
        foreach (var c in shownValues)
        {
            var (droppable, reason) = !canEdit ? (false, BoardReasons.ReadOnly)
                : c.Inactive ? (false, BoardReasons.Inactive)
                : c.TitleState is ReferenceInfo.Restricted or ReferenceInfo.Missing ? (false, BoardReasons.Restricted)
                : wf is not null ? StatusColumnDrop(c.RawKey, transitions!)
                : (true, (string?)null);
            var message = droppable ? null
                : reason == BoardReasons.NeedsApproval ? messages.Get(locale.Current, MessageText.BoardDropNeedsApproval)
                : messages.Get(locale.Current, MessageText.BoardDropNotAllowed, c.Title ?? "");
            columns.Add(new Column(c.Key, KindValue, c.Title, c.TitleState, c.Color, c.Value, c.Inactive, c.Total,
                new FieldCondition(groupBy, FilterOperator.Eq, [IndexOf(groupBy, c.RawKey)], null), droppable, reason, message));
        }
        if (otherTotal > 0)
        {
            ConditionNode notEmpty = new FieldCondition(groupBy, FilterOperator.IsNotEmpty, [], null);
            var condition = shownKeys.Count == 0 ? notEmpty
                : new ConditionGroup(true, [notEmpty, new FieldCondition(groupBy, FilterOperator.NotIn, shownKeys.Select(k => IndexOf(groupBy, k)).ToList(), null)]);
            columns.Add(new Column(OtherKey, KindOther, null, null, null, null, false, otherTotal, condition, false, BoardReasons.ReadOnly, null));
        }

        return (new Plan(visible, perms, editPerms, config, groupBy, query, pageSize, columns, transitions, truncated, maxColumns, canEdit), null);
    }

    /// <summary>
    /// 某一欄第 <paramref name="page"/> 頁的卡片。Next 是下一頁的游標「頁碼.版本」，沒有下一頁為 null；
    /// 版本是這一欄目前資料的指紋（筆數、Id 總和、最後修改時間）。帶了 <paramref name="expectedVersion"/> 而欄裡的資料已經變了，
    /// 位移式的下一頁會漏卡或重複，改回這一欄的第一頁並標 Reset，由前端整欄換掉（審查 r1 必修 4）。
    /// Total 是讀這一頁時這一欄的筆數（欄的總數在建 plan 時算，讀的期間可能已經變了）。
    /// 版本、總數、卡片在同一個一致讀取快照裡讀（審查 r3 必修）：分開讀時，中間有人移入又移出（版本前後相同）或在計數與取卡之間移入，
    /// 這一頁會漏卡，最後一頁又沒有下一頁可以發現。
    /// </summary>
    public async Task<(IReadOnlyList<BoardCard> Cards, string? Next, bool Reset, int Total)> CardsAsync(
        Plan plan, Column column, int page, string? expectedVersion, CancellationToken ct)
    {
        var filter = plan.Query.Filter is null ? column.Condition : new ConditionGroup(true, [plan.Query.Filter, column.Condition]);
        var (items, total, version, reset, read) = await snapshot.RunAsync(async () =>
        {
            var v = await ColumnVersionAsync(plan, filter, ct);
            // 帶來的版本和快照裡的不同：位移式的這一頁接不上上一頁，改讀第一頁並標 Reset（審查 r1 必修 4）
            var (p, changed) = expectedVersion is null || string.Equals(v, expectedVersion, StringComparison.Ordinal) ? (page, false) : (1, true);
            var (rows, count) = await plan.View.PageAsync(plan.Query with { Filter = filter, Page = p, Size = plan.PageSize }, ct);
            return (rows, count, v, changed, p);
        }, ct);
        page = read;
        var source = items.Select(r => r.SourceRow).ToList();
        var refs = await resolver.ResolveAsync(plan.Module, plan.Perms, source, ct);
        var userIds = await modules.ListUserIdsAsync(ct);
        var keep = new HashSet<string>(StringComparer.Ordinal) { plan.GroupBy.Key };
        var fields = plan.Module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        foreach (var id in plan.Config.Cards) if (fields.TryGetValue(id, out var f)) keep.Add(f.Key);
        if (plan.Config.ColorBy is { } color && fields.TryGetValue(color, out var cf)) keep.Add(cf.Key);

        // 修改範圍一律經 SQL 判斷（主控決定 T-02），一次查完這頁
        var editable = plan.EditPerms is { } editPerms
            ? await gate.With(plan.Module, editPerms).InScopeIdsAsync(items.Select(r => r.Id).ToList(), ct)
            : new HashSet<long>();
        var cards = new List<BoardCard>();
        foreach (var r in items)
        {
            var full = r.ToResponse(refs.GetValueOrDefault(r.Id));
            var trimmed = full with
            {
                Values = full.Values.Where(kv => keep.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value),
                References = full.References.Where(kv => keep.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value)
            };
            cards.Add(new BoardCard(trimmed, CanMove(plan, column, r.SourceRow, userIds, editable)));
        }
        // 金額位數（#532）只列卡片留下的欄位，整欄一批解
        var amounts = await scales.AmountScalesAsync(plan.Module, [.. source.Select((r, i) =>
            new ScaleFromResolver.AmountRow(RecordValueProcessor.Parse(r.ValuesJson), null, cards[i].Record.Values))], ct);
        for (var i = 0; i < cards.Count; i++)
            if (amounts[i] is { } found) cards[i] = cards[i] with { Record = cards[i].Record with { AmountScales = found } };
        var next = page * plan.PageSize < total ? $"{(page + 1).ToString(CultureInfo.InvariantCulture)}.{version}" : null;
        return (cards, next, reset, total);
    }

    /// <summary>欄版本 = 資料摘要加簽核條件：換了簽核篩選，即使筆數、Id 總和、最後異動時間剛好相同，版本也不同（#503 審查）。</summary>
    private async Task<string> ColumnVersionAsync(Plan plan, ConditionNode filter, CancellationToken ct)
    {
        var v = await plan.View.VersionAsync(plan.Query with { Filter = filter }, ct);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{v.Count}|{v.IdSum}|{v.LastModified}|{plan.Query.Approval}")));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>
    /// 卡片能不能拖：看板可改、不在「其他」欄、在修改範圍內、沒被規則鎖成全單唯讀，且分欄欄位對這筆記錄可寫——
    /// 可寫判斷和一般修改共用 <see cref="RecordValueProcessor.WritablePredicate"/>（規則唯讀、欄位唯讀、狀態機唯讀狀態只能改狀態欄）。
    /// 後端寫入時仍照一般修改全部檢查。
    /// </summary>
    private bool CanMove(Plan plan, Column column, Record r, IReadOnlySet<string> userIds, IReadOnlySet<long> editable)
    {
        if (!plan.CanEdit || column.Kind == KindOther || plan.EditPerms is not { } ep || !editable.Contains(r.Id)) return false;
        var values = RecordValueProcessor.Parse(r.ValuesJson);
        if (RuleEngine.Evaluate(plan.Module, values, values, registry, userIds, time.Today).ReadOnlyAll) return false;
        return RecordValueProcessor.WritablePredicate(plan.Module, values, ep, registry, userIds, time.Today)(plan.GroupBy);
    }

    /// <summary>游標：「頁碼.版本」（頁碼 2 起）；沒帶是第一頁；格式不對回 null。</summary>
    public static (int Page, string? Version)? ParseCursor(string? after)
    {
        if (string.IsNullOrEmpty(after)) return (1, null);
        var dot = after.IndexOf('.');
        if (dot <= 0 || dot == after.Length - 1) return null;
        var version = after[(dot + 1)..];
        return int.TryParse(after.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var page) && page >= 2
            && version.All(char.IsAsciiHexDigitLower) ? (page, version) : null;
    }

    private sealed record Candidate(string Key, string RawKey, string? Title, string? TitleState, string? Color, JsonElement? Value, bool Inactive, int Total);

    /// <summary>單選與狀態欄：選項依排序；狀態欄只列狀態流程裡的狀態；停用選項有卡片才出現；選項範圍外的選項不成欄（卡片進「其他」）。</summary>
    private List<Candidate> EnumColumns(Field field, Workflow? wf, EffectivePermissions perms, Dictionary<string, int> countOf)
    {
        var list = new List<Candidate>();
        foreach (var o in field.Options.OrderBy(o => o.Sequence).ThenBy(o => o.Id))
        {
            if (wf is not null && wf.States.All(s => s.OptionId != o.Id)) continue;
            if (perms.UnselectableOptionIds.Contains(o.Id)) continue;
            var key = $"opt_{o.Id}";
            var total = countOf.GetValueOrDefault(key);
            if (!o.Active && total == 0) continue;
            list.Add(new Candidate(key, key, o.LabelI18n.Resolve(locale.Current), null, o.Color, JsonSerializer.SerializeToElement(key), !o.Active, total));
        }
        return list;
    }

    /// <summary>使用者：篩選結果中出現過的使用者，依卡數多到少（同數依姓名）或依姓名。</summary>
    private async Task<List<Candidate>> UserColumnsAsync(Dictionary<string, int> countOf, RecordBoardConfig config, CancellationToken ct)
    {
        var names = await accounts.GetDisplayNamesAsync(countOf.Keys.ToList(), ct);
        var list = countOf.Select(kv => new Candidate(UserPrefix + kv.Key, kv.Key, names.GetValueOrDefault(kv.Key) ?? kv.Key, null, null,
            JsonSerializer.SerializeToElement(kv.Key), false, kv.Value)).ToList();
        return Order(list, config);
    }

    /// <summary>參照：篩選結果中出現過的被參照記錄；標題照清單的參照解析（看不到的不帶標題，標 restricted）。</summary>
    private async Task<List<Candidate>> ReferenceColumnsAsync(
        Module module, Field field, EffectivePermissions perms, Dictionary<string, int> countOf, RecordBoardConfig config, CancellationToken ct)
    {
        var keys = countOf.Keys.ToList();
        var isModule = field.Config.RefTarget?.Kind == ReferenceTarget.ModuleKind;
        JsonElement ValueOf(string key) => isModule && long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? JsonSerializer.SerializeToElement(id) : JsonSerializer.SerializeToElement(key);
        // 用一份只帶這個欄位值的暫時記錄，走清單同一套參照解析（目標讀取權、資料範圍、已刪除）
        var probes = keys.Select((k, i) => new Record
        {
            Id = i + 1, ModuleId = module.Id,
            ValuesJson = JsonSerializer.Serialize(new Dictionary<string, JsonElement> { [field.Key] = ValueOf(k) })
        }).ToList();
        var resolved = await resolver.ResolveAsync(module, perms, probes, ct);
        var list = keys.Select((k, i) =>
        {
            var info = resolved.GetValueOrDefault(i + 1)?.GetValueOrDefault(field.Key);
            var state = info?.State ?? ReferenceInfo.Restricted;
            return new Candidate(RefPrefix + k, k, state == ReferenceInfo.Ok ? info!.Title : null, state, null, ValueOf(k), info?.Inactive == true, countOf[k]);
        }).ToList();
        return Order(list, config);
    }

    private static List<Candidate> Order(List<Candidate> list, RecordBoardConfig config) => config.OrdersByTitle
        ? list.OrderBy(c => c.Title is null ? 1 : 0).ThenBy(c => c.Title, StringComparer.CurrentCulture).ThenBy(c => c.RawKey, StringComparer.Ordinal).ToList()
        : list.OrderByDescending(c => c.Total).ThenBy(c => c.Title is null ? 1 : 0).ThenBy(c => c.Title, StringComparer.CurrentCulture)
            .ThenBy(c => c.RawKey, StringComparer.Ordinal).ToList();

    private static IndexValue IndexOf(Field field, string rawKey) =>
        field.Type == FieldType.Enum ? new IndexValue(0, rawKey, null, null, null) : new IndexValue(0, null, null, null, rawKey);

    /// <summary>狀態欄的欄層級：有任何一條進到這一欄的轉移能放下就可以；否則取最具體的原因（需簽核優先）。</summary>
    private static (bool, string?) StatusColumnDrop(string to, IReadOnlyList<BoardTransition> transitions)
    {
        var into = transitions.Where(t => t.To == to).ToList();
        if (into.Any(t => t.Droppable)) return (true, null);
        if (into.Count == 0) return (false, BoardReasons.NoTransition);
        return (false, into.Any(t => t.Reason == BoardReasons.NeedsApproval) ? BoardReasons.NeedsApproval : into[0].Reason);
    }

    /// <summary>
    /// 每條轉移對目前使用者能不能放下（D-04，後端算好、前端不重算）：自動轉移不能手動、需簽核的要送簽、不在轉移群組的不能；
    /// 群組判斷沿用 <see cref="WorkflowEnforcer.PermittedTransitionsAsync"/>（含系統管理員略過群組的政策）。
    /// </summary>
    private async Task<IReadOnlyList<BoardTransition>> TransitionsAsync(
        Module module, Workflow wf, Field status, EffectivePermissions? editPerms, bool canEdit, CancellationToken ct)
    {
        IReadOnlyCollection<WorkflowTransition> permitted = editPerms is null ? [] : await workflow.PermittedTransitionsAsync(module, editPerms, ct) ?? [];
        string Label(long option) => status.Options.FirstOrDefault(o => o.Id == option)?.LabelI18n.Resolve(locale.Current) ?? "";
        var list = new List<BoardTransition>();
        foreach (var t in wf.Transitions)
        {
            var reason = t.Auto is not null ? BoardReasons.Auto
                : t.Approval is { Required: true } ? BoardReasons.NeedsApproval
                : !canEdit || !permitted.Contains(t) ? BoardReasons.NotPermitted
                : null;
            var message = reason is null ? null
                : reason == BoardReasons.NeedsApproval ? messages.Get(locale.Current, MessageText.BoardDropNeedsApproval)
                : messages.Get(locale.Current, MessageText.BoardDropNotAllowed, Label(t.To));
            list.Add(new BoardTransition($"opt_{t.From}", $"opt_{t.To}", reason is null, reason, message));
        }
        return list;
    }
}
