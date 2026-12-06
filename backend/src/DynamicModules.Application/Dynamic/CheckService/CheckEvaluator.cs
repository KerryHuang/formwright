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
public sealed record CheckGroup(string Id, IReadOnlyList<AggregateGroupKey> Keys, IReadOnlyDictionary<string, JsonElement?> Source);

/// <summary>
/// Violation 非 null 是違規訊息（未解析數字的樣板已套用）；Failure 非 null 是整筆要失敗的硬錯誤（索引不完整、溢位）。
/// ValueHidden／LimitHidden：違規時 Value／Limit 的來源使用者看不到，對外回傳數字的路徑（試跑）要拿掉（#85 審查）。
/// </summary>
public sealed record GroupOutcome(string? Violation, ServiceResult? Failure, decimal Value, decimal? Limit,
    bool ValueHidden = false, bool LimitHidden = false);

/// <summary>
/// 跨記錄驗證的求值核心（設計 §5.2），寫入後的 CheckStage 與設計器的試跑共用同一份。
/// 狀態是否符合 where 用記憶體內的條件求值；聚合走 SQL（組鍵與 where 同一套參數化轉換）。
/// 訊息的 <c>{value}</c>、<c>{limit}</c> 取自使用者看不到的欄位時換成「…」（票 #87，MCP 設計 §5.5）；畫面與 MCP 通道同一套判斷，
/// MCP 通道的「看不到」另含「不提供給 AI」（票 #85）。
/// </summary>
public class CheckEvaluator(IRecordRepository records, IModuleRepository modules, FieldTypeRegistry registry, IBusinessTime time,
    RequestLocale locale, ICurrentUser user, ApprovalHiddenFields hiddenFields)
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
    public CheckGroup? GroupOf(Prepared p, IReadOnlyDictionary<string, JsonElement?> values)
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
        return new CheckGroup(id.ToString(), keys, values);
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

        var value = sumField is null ? agg.Count : agg.ScaledSum / Pow10(ScaledNumber.ScaleOf(sumField));
        var message = def.Message.Resolve(locale.Current);
        var limit = await LimitAsync(def.Assert.Limit, group.Source, ct);
        if (limit is null)
            return new GroupOutcome($"{NoLimit}（{message}）", null, value, null, p.MaskNumbers && (await HiddenSourcesAsync(p, message, ct)).Value);
        if (Holds(def.Assert.Op, value, limit.Value)) return new GroupOutcome(null, null, value, limit);
        var (valueHidden, limitHidden) = await HiddenSourcesAsync(p, message, ct);
        message = await WithFieldValuesAsync(p, message, group.Source, ct);
        return new GroupOutcome(message.Replace("{value}", valueHidden ? McpAuditSummary.Elided : Format(value))
            .Replace("{limit}", limitHidden ? McpAuditSummary.Elided : Format(limit.Value)), null, value, limit, valueHidden, limitHidden);
    }

    /// <summary>
    /// 畫面與 MCP 通道都判斷（票 #85）：彙總用到的欄位（加總對象、條件、組鍵）有任一看不到，<c>{value}</c> 就不給；上限讀自看不到的欄位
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
        var valueHidden = wantValue && (hidden is null || CheckIndexer.IndexedFieldIds(def).Overlaps(hidden));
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
    /// 明細模組用最上層表頭的權限輸入（子表往上找到根表頭，同 AuthorizeDetailAsync，s2g5 審查 S2）；找不到表頭或根仍是明細回 null＝全部隱藏。
    /// 其餘用模組自己的。
    /// </summary>
    private async Task<IReadOnlySet<long>?> HiddenFieldsAsync(Module module, CancellationToken ct)
    {
        if (ModuleRelations.ParentKeyOf(module) is not { } parentKey) return await hiddenFields.ForUserAsync(module, user.UserId, ct);
        var parent = await modules.GetByKeyAsync(parentKey, includeChildren: true, ct);
        if (parent is not null && ModuleRelations.ParentKeyOf(parent) is { } rootKey)
        {
            parent = await modules.GetByKeyAsync(rootKey, includeChildren: true, ct);
            if (parent is null || ModuleRelations.IsDetail(parent)) return null;
        }
        return parent is null ? null : await hiddenFields.ForDetailUserAsync(parent, module, user.UserId, ct);
    }

    /// <summary><c>{f:&lt;欄位 Id&gt;}</c> 換成來源列的值（D-107）；使用者看不到、或讀不到權限時換成「…」，欄位不存在換成空字串。</summary>
    private async Task<string> WithFieldValuesAsync(Prepared p, string message, IReadOnlyDictionary<string, JsonElement?> source, CancellationToken ct)
    {
        if (!CheckMessageFields.Token().IsMatch(message)) return message;
        var hidden = await HiddenFieldsAsync(p.Module, ct);
        return CheckMessageFields.Token().Replace(message, m =>
        {
            if (!long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || !p.Fields.ContainsKey(id)) return "";
            if (hidden is null || hidden.Contains(id)) return McpAuditSummary.Elided;
            return source.GetValueOrDefault($"f_{id}") switch
            {
                { ValueKind: JsonValueKind.Number } n => n.TryGetDecimal(out var d) ? Format(d) : n.GetRawText(),
                { ValueKind: JsonValueKind.String } t => t.GetString() ?? "",
                _ => ""
            };
        });
    }

    private async Task<decimal?> LimitAsync(CheckLimit limit, IReadOnlyDictionary<string, JsonElement?> source, CancellationToken ct)
    {
        if (limit.Const is { } c) return c;
        if (limit.Via is not { } via) return limit.Field is { } own ? NumberOf(source, own) : null;
        if (!source.TryGetValue($"f_{via}", out var reference) || reference is not { ValueKind: not JsonValueKind.Null }) return null;
        var idText = reference.Value.ValueKind == JsonValueKind.Number ? reference.Value.GetRawText() : reference.Value.GetString();
        if (!long.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return null;
        var target = await records.GetAsync(id, ct);
        return target is null || limit.Field is not { } lf ? null : NumberOf(RecordValueProcessor.Parse(target.ValuesJson), lf);
    }

    private static decimal? NumberOf(IReadOnlyDictionary<string, JsonElement?> values, long fieldId) =>
        values.TryGetValue($"f_{fieldId}", out var v) && v is { ValueKind: JsonValueKind.Number } n && n.TryGetDecimal(out var d) ? d : null;

    private static bool Holds(string op, decimal value, decimal limit) => op switch
    {
        "gte" => value >= limit, "gt" => value > limit, "lte" => value <= limit, "lt" => value < limit, "eq" => value == limit,
        _ => false
    };

    private static string Format(decimal d) => d.ToString("0.############################", CultureInfo.InvariantCulture);

    private static decimal Pow10(int n)
    {
        var r = 1m;
        for (var i = 0; i < n; i++) r *= 10m;
        return r;
    }
}
