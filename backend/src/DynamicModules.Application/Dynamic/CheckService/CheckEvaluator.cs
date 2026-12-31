using DynamicModules.Domain.Authorization;
using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.McpService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;

namespace DynamicModules.Application.Dynamic.CheckService;

/// <summary>一個組：組鍵各欄位的索引值（null 代表這個欄位沒有值）與用來找上限的那筆記錄值。</summary>
/// <summary>RecordId：這組取樣的來源記錄（{f:} 帶出的就是它的值）；揭露前判斷操作者讀不讀得到它（fix2 N2）。null＝來源不明，一律不揭露。</summary>
public sealed record CheckGroup(string Id, IReadOnlyList<AggregateGroupKey> Keys, IReadOnlyDictionary<string, JsonElement?> Source, long? RecordId = null);

/// <summary>
/// Violation 非 null 是違規訊息（未解析數字的樣板已套用）；Failure 非 null 是整筆要失敗的硬錯誤（索引不完整、溢位）。
/// ValueHidden／LimitHidden：違規時 Value／Limit 的來源使用者看不到，對外回傳數字的路徑（試跑）要拿掉（#85 審查）。
/// </summary>
public sealed record GroupOutcome(string? Violation, ServiceResult? Failure, decimal Value, decimal? Limit,
    bool ValueHidden = false, bool LimitHidden = false)
{
    /// <summary>組內筆數。</summary>
    public long Count { get; init; }
}

/// <summary>
/// 跨記錄驗證的求值核心（設計 §5.2），寫入後的 CheckStage 與設計器的試跑共用同一份。
/// 狀態是否符合 where 用記憶體內的條件求值；聚合走 SQL（組鍵與 where 同一套參數化轉換）。
/// 訊息的 <c>{value}</c>、<c>{limit}</c> 取自使用者看不到的欄位時換成「…」（票 #87，MCP 設計 §5.5）；畫面與 MCP 通道同一套判斷，
/// MCP 通道的「看不到」另含「不提供給 AI」（票 #85）。
/// </summary>
public class CheckEvaluator(IRecordRepository records, IModuleRepository modules, FieldTypeRegistry registry, IBusinessTime time,
    RequestLocale locale, ICurrentUser user, ApprovalHiddenFields hiddenFields, EventService.MatchDisclosure disclosure)
{
    public const string NoLimit = "找不到上限";
    public const string Incomplete = "存檔檢查的索引不完整，請重新儲存這個檢查以重建索引";
    public const string Overflow = "加總超出可計算範圍";

    /// <summary>
    /// 一次求值（寫入後的 CheckStage 一輪、或一次試跑）的準備結果，只活在那一次呼叫裡。
    /// <see cref="HiddenSources"/> 快取遮罩判斷：同一個檢查、同一位使用者，各違規組共用（票 #89）。
    /// <see cref="MaskNumbers"/>：結果會帶出數字欄位（試跑），不論訊息樣板有沒有 <c>{value}</c>、<c>{limit}</c> 都判斷遮罩。
    /// 帶可變快取所以是 class 不是 record：快取不參與相等比較，也不會被 <c>with</c> 複製（#96）。
    /// </summary>
    public sealed class Prepared(Module module, ModuleCheck check, ConditionNode? where, Dictionary<long, Field> fields)
    {
        /// <summary>明細模組：表頭處於取消類狀態的列不計（s2g2 設計 §7.2）；不是明細、表頭沒有流程或沒有取消類狀態時為 null（狀態讀記錄值，不靠索引）。</summary>
        public AggregateCancelledParents? CancelledParents { get; init; }
        public Module Module { get; } = module;
        public ModuleCheck Check { get; } = check;
        public ConditionNode? Where { get; } = where;
        public Dictionary<long, Field> Fields { get; } = fields;
        internal (bool Value, bool Limit)? HiddenSources { get; set; }
        /// <summary>來源記錄讀不讀得到（fix2 N2）：記錄 Id → 結果；根表頭模組 Id → 模組層級讀取權（null＝讀不到）。</summary>
        internal Dictionary<long, bool> Readable { get; } = [];
        internal Dictionary<long, EffectivePermissions?> RootViews { get; } = [];
        internal bool MaskNumbers { get; init; }
        /// <summary>進入狀態時檢查的基準日（D-105 asOf）：條件與聚合的「今天」改用它；null 用業務日。</summary>
        public DateOnly? AsOf { get; set; }
    }

    /// <summary>
    /// where 用列表篩選的規則解析（欄位已確保可篩選）；解析失敗代表定義壞掉，回傳 failure。
    /// <paramref name="maskNumbers"/>：呼叫端會把 <see cref="GroupOutcome.Value"/>／<see cref="GroupOutcome.Limit"/> 交給使用者（試跑）。
    /// </summary>
    public async Task<(Prepared? Prepared, ServiceResult? Failure)> PrepareAsync(Module module, ModuleCheck check, CancellationToken ct,
        bool maskNumbers = false)
    {
        ConditionNode? node = null;
        if (check.Definition.Where is { ValueKind: JsonValueKind.Object } where)
        {
            var parsed = ConditionParser.Parse(where, module, registry, ConditionUsage.ListFilter, await modules.ListUserIdsAsync(ct));
            if (parsed.Error is not null) return (null, ServiceResult.Conflict($"檢查「{check.Key}」的條件已不可用：{parsed.Error}"));
            node = parsed.Node;
        }
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        return (new Prepared(module, check, node, fields) { MaskNumbers = maskNumbers, CancelledParents = await CancelledParentsAsync(module, ct) }, null);
    }

    private async Task<AggregateCancelledParents?> CancelledParentsAsync(Module module, CancellationToken ct)
    {
        if (ModuleRelations.DetailFieldOf(module) is not { Config.RefTarget.Key: { } parentKey } detail) return null;
        if (await modules.GetByKeyAsync(parentKey, true, ct) is not { } parent) return null;
        // 子表（D-110）：表頭在上兩層，經明細列的表頭欄位找
        Field? lineDetail = null;
        if (ModuleRelations.DetailFieldOf(parent) is { Config.RefTarget.Key: { } headerKey } lineField)
        {
            if (await modules.GetByKeyAsync(headerKey, true, ct) is not { } header) return null;
            (lineDetail, parent) = (lineField, header);
        }
        if (parent.Workflow is not { } wf) return null;
        var status = parent.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId);
        if (status is null) return null;
        var cancelled = wf.States.Where(s => s.Cancelled).Select(s => $"opt_{s.OptionId}").ToList();
        return cancelled.Count == 0 ? null : new AggregateCancelledParents(detail.Id, parent.Id, status.Key, cancelled) { LineDetailFieldId = lineDetail?.Id };
    }

    /// <summary>這個狀態（寫入前或寫入後的值）符合 where 才有組。</summary>
    public CheckGroup? GroupOf(Prepared p, IReadOnlyDictionary<string, JsonElement?> values, long? recordId = null)
    {
        if (!ConditionEvaluator.Evaluate(p.Where, values, registry, p.AsOf ?? time.Today)) return null;
        var keys = new List<AggregateGroupKey>();
        var id = new System.Text.StringBuilder();
        foreach (var fid in p.Check.Definition.GroupBy ?? [])
        {
            var field = p.Fields[fid];
            IndexValue? iv = null;
            if (values.TryGetValue(field.Key, out var v) && v is { ValueKind: not JsonValueKind.Null })
                iv = registry.Get(field.Type).ToIndex(v.Value, field).FirstOrDefault();
            keys.Add(new AggregateGroupKey(field, iv));
            // 文字值可以含任何字元，用分隔符串接會讓不同的組鍵串出同一個 Id；用 JSON 陣列編碼才無歧義
            id.Append(JsonSerializer.Serialize(iv is null
                ? new object?[] { fid }
                : [fid, iv.TextValue, iv.NumberValue?.ToString("R", CultureInfo.InvariantCulture), iv.DateValue?.ToString("O", CultureInfo.InvariantCulture), iv.RefKey]));
        }
        return new CheckGroup(id.ToString(), keys, values, recordId);
    }

    public async Task<GroupOutcome> EvaluateAsync(Prepared p, CheckGroup group, CancellationToken ct)
    {
        var def = p.Check.Definition;
        var sumField = def.Function == "sum" && def.FieldId is { } sid ? p.Fields[sid] : null;
        AggregateResult agg;
        try
        {
            agg = await records.AggregateAsync(new AggregateQuery(p.Module.Id, group.Keys, p.Where, sumField, p.AsOf ?? time.Today, p.CancelledParents), ct);
        }
        catch (AggregateOverflowException)
        {
            return new GroupOutcome(null, ServiceResult.Conflict(Overflow), 0, null);
        }
        if (agg.MissingScaled > 0) return new GroupOutcome(null, ServiceResult.Conflict(Incomplete), 0, null);

        var value = sumField is null ? agg.Count : agg.ScaledSum / ScaledNumber.Pow10(ScaledNumber.ScaleOf(sumField));
        var message = def.Message.Resolve(locale.Current);
        var (limit, limitTarget) = await LimitAsync(def.Assert.Limit, group.Source, ct);
        // 組裡已經沒有任何列（取消、改到別組）時，上限檢查沒有東西可超限：讀不到上限、上限是 0 或負數都不擋，上限事後調整不溯及既有單據
        if (EmptyIsWithinUpper(def.Assert.Op, agg.Count)) return new GroupOutcome(null, null, value, limit) { Count = agg.Count };
        if (limit is null)
            return new GroupOutcome($"{NoLimit}（{message}）", null, value, null, p.MaskNumbers && (await HiddenSourcesAsync(p, message, ct)).Value) { Count = agg.Count };
        if (Holds(def.Assert.Op, value, limit.Value)) return new GroupOutcome(null, null, value, limit) { Count = agg.Count };
        var (valueHidden, limitHidden) = await HiddenSourcesAsync(p, message, ct);
        // 上限的來源記錄逐組判斷（複審 G1）：欄位可見性之外，讀自本筆或經參照的那筆都要操作者讀得到（根表頭範圍），否則不揭露
        if (!limitHidden && (p.MaskNumbers || message.Contains("{limit}")) && !await LimitSourceReadableAsync(p, group, limitTarget, ct)) limitHidden = true;
        message = await WithFieldValuesAsync(p, message, group, ct);
        return new GroupOutcome(message.Replace("{value}", valueHidden ? McpAuditSummary.Elided : Format(value))
            .Replace("{limit}", limitHidden ? McpAuditSummary.Elided : Format(limit.Value)), null, value, limit, valueHidden, limitHidden) { Count = agg.Count };
    }

    /// <summary>
    /// 畫面與 MCP 通道都判斷（票 #85）：彙總用到的欄位（加總對象、條件、組鍵）有任一看不到，或讀取範圍不是全部（F權1），<c>{value}</c> 就不給；上限讀自看不到的欄位
    /// （本筆的上限欄位、參照欄位、或被參照記錄的上限欄位）時 <c>{limit}</c> 不給。看不到的欄位沿用權限解析（<see cref="ApprovalHiddenFields"/>，
    /// MCP 通道另併入「不提供給 AI」與依賴它的公式、彙總；畫面通道的系統管理員看得到全部；明細模組與 AuthorizeDetailAsync 同一條規則，
    /// 見 <see cref="PermissionResolver.ResolveDetail"/>）；讀不到權限輸入、找不到表頭或上限來源模組一律不給（fail closed）。
    /// 結果只看檢查定義、使用者與通道，快取在 <see cref="Prepared"/>。
    /// </summary>
    private async Task<(bool Value, bool Limit)> HiddenSourcesAsync(Prepared p, string message, CancellationToken ct) =>
        p.HiddenSources ??= await ComputeHiddenSourcesAsync(p, message, ct);

    private async Task<(bool Value, bool Limit)> ComputeHiddenSourcesAsync(Prepared p, string message, CancellationToken ct)
    {
        var def = p.Check.Definition;
        var wantValue = p.MaskNumbers || message.Contains("{value}");
        var wantLimit = (p.MaskNumbers || message.Contains("{limit}")) && def.Assert.Limit.Const is null;
        if (!wantValue && !wantLimit) return (false, false);

        var hidden = await HiddenFieldsAsync(p.Module, ct);
        // 彙總涵蓋同組的全部記錄（守衛照全量算），操作者的讀取範圍不是全部時無法證明來源都讀得到，{value} 一律不給（最終審查 F權1）
        var valueHidden = wantValue && (hidden is null || CheckIndexer.IndexedFieldIds(def).Overlaps(hidden) || !await WholeScopeAsync(p, ct));
        if (!wantLimit) return (valueHidden, false);

        var limit = def.Assert.Limit;
        if (hidden is null || limit.Field is not { } lf) return (valueHidden, true);
        if (limit.Via is not { } via) return (valueHidden, hidden.Contains(lf));
        if (hidden.Contains(via)) return (valueHidden, true);
        var target = await modules.GetByFieldIdAsync(lf, ct);
        var targetHidden = target is null ? null : await HiddenFieldsAsync(target, ct);
        return (valueHidden, targetHidden is null || targetHidden.Contains(lf));
    }

    /// <summary>
    /// 操作者對最上層表頭模組的讀取範圍不受限（擁有者不限）：可讀且範圍是全部才回 true；找不到上層或讀不到權限輸入一律 false（fail closed）。
    /// </summary>
    private async Task<bool> WholeScopeAsync(Prepared p, CancellationToken ct)
    {
        var module = p.Module;
        while (ModuleRelations.ParentKeyOf(module) is { } parentKey)
        {
            if (await modules.GetByKeyAsync(parentKey, includeChildren: true, ct) is not { } parent) return false;
            module = parent;
        }
        if (!p.RootViews.TryGetValue(module.Id, out var view)) p.RootViews[module.Id] = view = await disclosure.ModuleViewAsync(module, ct);
        return view is { Records.IsAll: true };
    }

    /// <summary>
    /// 明細模組用最上層表頭的權限輸入（子表往上找到根表頭，同 AuthorizeDetailAsync，s2g5 審查 S2）；找不到表頭或根仍是明細回 null＝全部隱藏。
    /// 其餘用模組自己的。明細（含子表的父明細）參照缺表頭目標也回 null（#507）。
    /// </summary>
    private async Task<IReadOnlySet<long>?> HiddenFieldsAsync(Module module, CancellationToken ct)
    {
        if (!ModuleRelations.IsDetail(module)) return await hiddenFields.ForUserAsync(module, user.UserId, ct);
        if (ModuleRelations.ParentKeyOf(module) is not { } parentKey) return null;
        var parent = await modules.GetByKeyAsync(parentKey, includeChildren: true, ct);
        if (parent is not null && ModuleRelations.IsDetail(parent))
        {
            if (ModuleRelations.ParentKeyOf(parent) is not { } rootKey) return null;
            parent = await modules.GetByKeyAsync(rootKey, includeChildren: true, ct);
            if (parent is null || ModuleRelations.IsDetail(parent)) return null;
        }
        return parent is null ? null : await hiddenFields.ForDetailUserAsync(parent, module, user.UserId, ct);
    }

    /// <summary>
    /// <c>{f:&lt;欄位 Id&gt;}</c> 換成來源列的值（D-107）；欄位不存在換成空字串。
    /// 揭露前（fix2 N2）：操作者要讀得到來源記錄（<see cref="ReadableAsync"/>：模組可讀、讀取權、根表頭範圍），且看得到該欄位，否則換成「…」。
    /// 參照欄位（fix2 C2）換成被參照記錄的標題，同 D-112：看得到那筆與它的標題欄位才帶出，否則「…」。
    /// </summary>
    private async Task<string> WithFieldValuesAsync(Prepared p, string message, CheckGroup group, CancellationToken ct)
    {
        if (!CheckMessageFields.Token().IsMatch(message)) return message;
        var readable = await ReadableAsync(p, group.RecordId, ct);
        var hidden = readable ? await HiddenFieldsAsync(p.Module, ct) : null;
        var texts = new Dictionary<string, string>();
        foreach (var token in CheckMessageFields.Token().Matches(message).Select(m => m.Groups[1].Value).Distinct())
        {
            if (!long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || !p.Fields.TryGetValue(id, out var field)) { texts[token] = ""; continue; }
            if (hidden is null || hidden.Contains(id)) { texts[token] = McpAuditSummary.Elided; continue; }
            texts[token] = group.Source.GetValueOrDefault(field.Key) switch
            {
                { ValueKind: JsonValueKind.Number or JsonValueKind.String } r when field.Type == FieldType.Reference
                    => long.TryParse(Domain.FieldTypes.Handlers.ReferenceHandler.KeyOf(r), NumberStyles.None, CultureInfo.InvariantCulture, out var refId)
                        ? await ReferencedTitleAsync(refId, ct) : "",
                { ValueKind: JsonValueKind.Number } n => n.TryGetDecimal(out var d) ? Format(d) : n.GetRawText(),
                { ValueKind: JsonValueKind.String } t => t.GetString() ?? "",
                _ => ""
            };
        }
        return CheckMessageFields.Token().Replace(message, m => texts.GetValueOrDefault(m.Groups[1].Value, ""));
    }

    /// <summary>被參照記錄的標題：操作者看得到它與它的標題欄位才回，否則「…」（同撞號訊息，D-112）。</summary>
    private async Task<string> ReferencedTitleAsync(long recordId, CancellationToken ct)
    {
        if (await records.GetAsync(recordId, ct) is not { } referenced) return "";
        var module = await modules.GetByIdAsync(referenced.ModuleId, includeChildren: true, ct);
        return module is null ? McpAuditSummary.Elided : await disclosure.TitleAsync(module, referenced, ct) ?? McpAuditSummary.Elided;
    }

    /// <summary>
    /// 操作者讀不讀得到這筆來源記錄（fix2 N2）：往上找到根表頭記錄，根表頭模組可讀、有讀取權、記錄在讀取範圍內才算。
    /// 以目前請求的使用者判斷，事件以系統身分寫入的列也一樣；記錄不明、找不到上層或讀不到權限輸入一律當讀不到（fail closed）。
    /// </summary>
    public Task<bool> ReadableAsync(Prepared p, long? recordId, CancellationToken ct) => ReadableAsync(p, p.Module, recordId, ct);

    /// <summary>
    /// 試跑用（#539 修正第一輪）：操作者讀得到時交出這筆來源記錄，值與範圍判斷同一次查詢（範圍取根表頭的讀取範圍、經明細欄位逐層回到根表頭）；
    /// 讀不到回 null。結果同時記進 <see cref="ReadableAsync"/> 的快取，之後揭露 {f:} 時的判斷與這次一致。
    /// </summary>
    public Task<Record?> ReadSeenAsync(Prepared p, long recordId, CancellationToken ct) => SeenAsync(p, p.Module, recordId, ct);

    private async Task<Record?> SeenAsync(Prepared p, Module module, long id, CancellationToken ct)
    {
        Record? Done(Record? r)
        {
            p.Readable[id] = r is not null;
            return r;
        }
        var links = new List<Field>();
        var root = module;
        while (ModuleRelations.DetailFieldOf(root) is { } parentField)
        {
            if (ModuleRelations.ParentKeyOf(root) is not { } pk || await modules.GetByKeyAsync(pk, includeChildren: true, ct) is not { } parent) return Done(null);
            links.Add(parentField);
            root = parent;
        }
        if (!p.RootViews.TryGetValue(root.Id, out var view)) p.RootViews[root.Id] = view = await disclosure.ModuleViewAsync(root, ct);
        if (view is null) return Done(null);
        var scope = view.Records;
        for (var i = links.Count - 1; i >= 0; i--) scope = scope.UnderParent(links[i]);
        return Done((await records.ListInScopeAsync(module.Id, [id], scope, ct)).FirstOrDefault(r => !r.DeleteFlag));
    }

    /// <summary><paramref name="module"/> 是記錄所屬的模組（經參照讀上限時是被參照的模組）；快取以記錄 Id 為鍵。</summary>
    private async Task<bool> ReadableAsync(Prepared p, Module module, long? recordId, CancellationToken ct)
    {
        if (recordId is not { } id) return false;
        if (p.Readable.TryGetValue(id, out var known)) return known;
        var record = await records.GetAsync(id, ct);
        while (record is not null && ModuleRelations.DetailFieldOf(module) is { } parentField)
        {
            var parentId = RecordValueProcessor.Parse(record.ValuesJson).GetValueOrDefault(parentField.Key) is { ValueKind: JsonValueKind.Number or JsonValueKind.String } v
                && long.TryParse(Domain.FieldTypes.Handlers.ReferenceHandler.KeyOf(v), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : (long?)null;
            var parent = ModuleRelations.ParentKeyOf(module) is { } pk ? await modules.GetByKeyAsync(pk, includeChildren: true, ct) : null;
            if (parent is null || parentId is null) { record = null; break; }
            module = parent;
            record = await records.GetAsync(parentId.Value, ct);
        }
        var ok = false;
        if (record is { DeleteFlag: false })
        {
            if (!p.RootViews.TryGetValue(module.Id, out var view)) p.RootViews[module.Id] = view = await disclosure.ModuleViewAsync(module, ct);
            ok = view is not null && await records.InScopeAsync(view, module, record, ct);
        }
        p.Readable[id] = ok;
        return ok;
    }

    /// <summary>
    /// 上限的來源記錄操作者讀不讀得到（複審 G1）：常數上限不必判斷；讀自本筆時看本筆（同 {f:}）；經參照時本筆與被參照的那筆都要讀得到。
    /// 參照解析不出 Id、被參照的記錄不存在（上限可能已先讀到、之後才被並行刪除）或讀不到模組，一律當讀不到（fail closed，複審 H1）。
    /// 經參照時上限照守衛語意以全量讀取計算（<paramref name="limitTarget"/>），揭露前以帶範圍的查詢再讀一次，
    /// 版本（RowVersion）不同表示算上限的那個版本操作者不一定讀得到，一律不給（#539 修正第一輪）。
    /// </summary>
    private async Task<bool> LimitSourceReadableAsync(Prepared p, CheckGroup group, Record? limitTarget, CancellationToken ct)
    {
        var limit = p.Check.Definition.Assert.Limit;
        if (limit.Const is not null) return true;
        if (!await ReadableAsync(p, group.RecordId, ct)) return false;
        if (limit.Via is null) return true;
        if (limitTarget is null) return false;   // 找不到來源（含上限讀到後被並行刪除）一律不給（複審 H1）
        return await modules.GetByIdAsync(limitTarget.ModuleId, includeChildren: true, ct) is { } targetModule
            && await SeenAsync(p, targetModule, limitTarget.Id, ct) is { } seen && seen.RowVersion == limitTarget.RowVersion;
    }

    /// <summary>上限值；經參照時一併交出算上限用的被參照記錄（揭露前比對版本用）。</summary>
    /// <param name="read">讀被參照記錄的方式；沒給就逐筆查，一次判斷很多組的呼叫端給整批讀好的。</param>
    internal async Task<(decimal? Value, Record? Target)> LimitAsync(CheckLimit limit, IReadOnlyDictionary<string, JsonElement?> source, CancellationToken ct,
        Func<long, Record?>? read = null)
    {
        if (limit.Const is { } c) return (c, null);
        if (limit.Via is not { } via) return (limit.Field is { } own ? NumberOf(source, own) : null, null);
        if (!source.TryGetValue($"f_{via}", out var reference) || reference is not { ValueKind: not JsonValueKind.Null }) return (null, null);
        var idText = reference.Value.ValueKind == JsonValueKind.Number ? reference.Value.GetRawText() : reference.Value.GetString();
        if (!long.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return (null, null);
        var target = read is null ? await records.GetAsync(id, ct) : read(id);
        return target is null || limit.Field is not { } lf ? (null, target) : (NumberOf(RecordValueProcessor.Parse(target.ValuesJson), lf), target);
    }

    internal static decimal? NumberOf(IReadOnlyDictionary<string, JsonElement?> values, long fieldId) =>
        values.TryGetValue($"f_{fieldId}", out var v) && v is { ValueKind: JsonValueKind.Number } n && n.TryGetDecimal(out var d) ? d : null;

    /// <summary>沒有任何列的組一律符合上限（lte／lt）。</summary>
    internal static bool EmptyIsWithinUpper(string op, long count) => count == 0 && op is "lte" or "lt";

    internal static bool Holds(string op, decimal value, decimal limit) => op switch
    {
        "gte" => value >= limit, "gt" => value > limit, "lte" => value <= limit, "lt" => value < limit, "eq" => value == limit,
        _ => false
    };

    private static string Format(decimal d) => d.ToString("0.############################", CultureInfo.InvariantCulture);
}
