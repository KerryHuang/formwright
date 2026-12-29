using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Text;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>規則求值需要的環境；today 取自 IBusinessTime，locale 是規則訊息要解析的請求語系（ICurrentLocale）。</summary>
/// <summary>Locale：回給使用者的訊息語系（請求語系＋退回鏈），Messages 沿它的鏈取句子（語系包 i4c 計畫判斷 7）。SystemLocale：寫進記錄或記錄檔的文字（標題樣板的選項標籤、凍結例外的 Message）用的系統預設語系（N1）；null 為繁中。</summary>
/// <summary>Formula：公式求值環境（日曆快照、營運時區，HRM 設計 §6.3）；null 時用沒有日曆的環境（日曆函數回空白）。</summary>
public sealed record RuleContext(DateOnly Today, LocaleContext Locale, IMessageCatalog Messages, LocaleContext? SystemLocale = null, FormulaEnv? Formula = null);

/// <summary>把輸入值依欄位型別正規化、套預設值、算公式，再套規則（必填、下拉連動、驗證），並與舊值合併。</summary>
public static class RecordValueProcessor
{
    /// <summary>整筆記錄層級的錯誤鍵：全單唯讀，或驗證規則的目標欄位使用者都看不到。</summary>
    public const string RecordErrorKey = "_record";
    public const int MaxTitleLength = 200;

    /// <summary>
    /// 順序（已定決策 18）：權限、Config.ReadOnly、規則唯讀（以舊值求值）決定哪些欄位可寫 → 正規化 → 公式 →
    /// 用合併後的值求規則 → 必填、下拉連動、驗證。自動編號不在這裡，由 handler 在全部通過後才取號。
    /// </summary>
    /// <param name="previous">null 表示新增；有值表示修改（沒帶的鍵保留舊值）。</param>
    /// <param name="parentValues">明細列新增時，表頭這次存檔後啟用中欄位的值（Field.Key → 值）；ParentDefaultFieldId 從這裡取。</param>
    /// <param name="systemKeys">值由系統填入（帶值、單據轉換）的欄位鍵：不受欄位唯讀、唯讀權限與規則唯讀限制，仍照型別正規化。</param>
    /// <param name="frozen">這筆記錄已有事件事實（已記帳，設計 §4.7）：除狀態欄位外不能寫，公式不重算、保留記帳當時的值。</param>
    /// <param name="frozenWritable">已記帳時仍可寫的表頭欄位：隨這次狀態變更才必填的欄位（<c>EventFactLock.RequiredByStatusChange</c>）與入帳後仍可補的註記欄位（<c>EventFactLock.AnnotationKeysOf</c>，fl1）。</param>
    /// <param name="keepComputed">簽核鎖定中的記錄要保留舊值的計算欄位 Id（公式、彙總，設計 §9.3）：這次存檔不重算、不套用 rollupValues，依賴它們的公式用保留的值。</param>
    /// <param name="rollupValues">這次存檔在記憶體算好的彙總值（null 值表示移除），在公式之前寫入，公式與規則看得到新值；沒給的彙總欄位保留舊值。</param>
    /// <param name="patternExempt">不檢查文字樣式（s3c K-10）的欄位鍵：沖銷照原分錄鏡像的值視同未變動。</param>
    /// <param name="requiredMissing">有給時收集「必填卻沒有值」的欄位鍵；呼叫端要分辨這類錯誤時用它，不比對訊息文字（必填訊息可自訂）。</param>
    /// <param name="requiredAnyway">必填照最終值檢查、不套「使用者不可寫就不檢查」豁免的欄位鍵：互動挑選因來源讀不到而沒推得的目的欄位（I-55）。</param>
    /// <param name="alongStatus">隨這次合法的狀態轉移才必填的欄位（fl1 第三次複審 R3）：唯讀狀態、已記帳時照樣可寫，必填照常檢查；同一份要傳給 <see cref="WritablePredicate"/>。</param>
    public static (Dictionary<string, JsonElement?> values, Dictionary<string, string[]> errors) Process(
        Module module,
        IReadOnlyDictionary<string, JsonElement?> input,
        IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlySet<string> userIds,
        FieldTypeRegistry registry,
        EffectivePermissions permissions,
        RuleContext rules,
        IReadOnlyDictionary<long, IReadOnlySet<string>>? validRefKeys = null,
        IReadOnlyDictionary<string, JsonElement?>? rollupValues = null,
        IReadOnlyDictionary<string, JsonElement?>? parentValues = null,
        IReadOnlySet<string>? systemKeys = null,
        bool frozen = false,
        IReadOnlySet<long>? keepComputed = null,
        ISet<string>? requiredMissing = null,
        IReadOnlySet<string>? frozenWritable = null,
        IReadOnlyDictionary<string, int>? scaleOverrides = null,
        IReadOnlySet<string>? patternExempt = null,
        IReadOnlySet<string>? requiredAnyway = null,
        IReadOnlySet<string>? alongStatus = null)
    {
        var values = previous is null ? [] : new Dictionary<string, JsonElement?>(previous);
        var errors = new Dictionary<string, string[]>();
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        RejectFrozenChanges(fields, input, previous, registry, permissions, userIds, validRefKeys, systemKeys, rules.SystemLocale);
        bool IsFrozen(Field f) => permissions.Frozen.ContainsKey(f.Id);

        var stored = previous is null ? null : RuleEngine.Evaluate(module, previous, previous, registry, userIds, rules.Today);
        if (stored is { ReadOnlyAll: true })
        {
            errors[RecordErrorKey] = [rules.Messages.Get(rules.Locale, MessageText.RecordReadOnly)];
            return (values, errors);
        }

        // 無權寫入（權限、Config.ReadOnly、規則唯讀、狀態機唯讀狀態）：忽略輸入、保留舊值、新增只套預設值、不檢查必填
        var userWritable = BuildWritable(permissions, stored);
        bool Writable(Field f) => !FieldRules.IsComputed(f.Type) && !IsWorkflowLocked(module, previous, f, frozen && frozenWritable?.Contains(f.Key) != true, alongStatus) && !IsFrozen(f)
            && (systemKeys?.Contains(f.Key) == true || userWritable(f));

        foreach (var field in fields.Where(f => !FieldRules.IsComputed(f.Type)))
        {
            JsonElement? raw = null;
            var provided = Writable(field) && input.TryGetValue(field.Key, out raw);
            var fromDefault = false;
            if (!provided && previous is null && !IsFrozen(field) && DynamicDefaultOf(field, rules.Today, parentValues) is { } dflt)
            {
                raw = dflt;
                provided = true;
                fromDefault = true;
            }
            if (!provided) continue;

            JsonElement? prev = previous is not null && previous.TryGetValue(field.Key, out var p) ? p : null;
            var ctx = new FieldTypeContext(
                field.Options.Where(o => o.Active && !permissions.UnselectableOptionIds.Contains(o.Id)).Select(o => o.Id).ToHashSet(),
                field.Options.Select(o => o.Id).ToHashSet(),
                field.Options.ToDictionary(o => o.Id, o => o.Sequence),
                prev, userIds, validRefKeys?.GetValueOrDefault(field.Id)) { CheckPattern = patternExempt?.Contains(field.Key) != true };
            var result = registry.Get(field.Type).Normalize(raw, field, ctx);
            if (!result.IsValid)
            {
                // 預設值已不合法（如預設選項被停用）：視同沒有預設值，必填檢查照常；多語參數（欄位標籤）依請求語系解析
                if (!fromDefault) errors[field.Key] = [rules.Messages.Get(rules.Locale, result.Error!,
                    (result.ErrorArgs ?? []).Select(a => a is I18nText t ? t.Resolve(rules.Locale.Locale, rules.Locale.Fallbacks) : a).ToArray())];
            }
            else if (result.Value is null) values.Remove(field.Key);
            else values[field.Key] = result.Value;
        }
        var normalizeFailed = errors.Count > 0;

        var keptKeys = keepComputed is null ? null : fields.Where(f => keepComputed.Contains(f.Id)).Select(f => f.Key).ToHashSet();
        foreach (var (key, value) in rollupValues ?? new Dictionary<string, JsonElement?>())
            if (keptKeys?.Contains(key) == true) continue;
            else if (value is null) values.Remove(key);
            else values[key] = value;
        var formulaIssues = new Dictionary<string, string>();
        if (!frozen) ApplyFormulas(module, values, rules.Formula ?? FormulaEnv.Plain(rules.Today), permissions.Frozen, keepComputed, scaleOverrides, formulaIssues);
        // 日曆函數區間超過上限（HRM 設計 §6.3）：公式欄位是空白，存檔時說明原因；看不到該欄位的人掛在整筆
        foreach (var (key, issue) in formulaIssues)
            if (issue == FormulaIssues.RangeTooLong)
            {
                var target = fields.FirstOrDefault(f => f.Key == key) is { } ff && permissions.CanSee(ff) ? key : RecordErrorKey;
                if (!errors.ContainsKey(target))
                    errors[target] = [rules.Messages.Get(rules.Locale, MessageText.FormulaRangeTooLong, Domain.Calendars.WorkCalendar.MaxRangeDays)];
            }
        var outcome = RuleEngine.Evaluate(module, values, previous, registry, userIds, rules.Today);

        foreach (var field in fields.Where(f => outcome.RequiredFieldIds.Contains(f.Id) && (Writable(f) || requiredAnyway?.Contains(f.Key) == true)))
            if (!errors.ContainsKey(field.Key) && IsEmpty(values.GetValueOrDefault(field.Key)))
            {
                // 預設鏈的查表項已求值但查不到：說明查不到的原因，取代一般的必填訊息（tx1a §8.5）
                var custom = outcome.RequiredMessages.GetValueOrDefault(field.Id)?.Resolve(rules.Locale);
                errors[field.Key] = [Dynamic.References.ChainLookupMisses.Get(input, field.Key)?.Resolve(rules.Messages, rules.Locale)
                    ?? (string.IsNullOrEmpty(custom) ? rules.Messages.Get(rules.Locale, MessageText.Required) : custom)];
                requiredMissing?.Add(field.Key);
            }

        // 無權寫入（含權限隱藏）的欄位不檢查範圍，值不會被這次存檔改動。可選範圍沒變（和舊值求值的結果相同）時，只檢查和舊值不同的選項
        // （multienum 即新加入的），舊的停用／超範圍值不擋存檔；範圍因這次存檔而變了（如上層被改掉），整個值都要重驗。
        foreach (var (fieldId, allowed) in outcome.AllowedOptions)
        {
            var field = fields.FirstOrDefault(f => f.Id == fieldId);
            if (field is null || !Writable(field) || errors.ContainsKey(field.Key)) continue;
            var rangeChanged = stored is null || !stored.AllowedOptions.TryGetValue(fieldId, out var before) || !before.SetEquals(allowed);
            var checkedIds = OptionIdsOf(values.GetValueOrDefault(field.Key));
            if (!rangeChanged) checkedIds = checkedIds.Except(OptionIdsOf(previous!.GetValueOrDefault(field.Key)));
            if (checkedIds.Any(id => !allowed.Contains(id))) errors[field.Key] = [rules.Messages.Get(rules.Locale, MessageText.OptionOutOfRange)];
        }

        if (!normalizeFailed)
            foreach (var (targetIds, message) in outcome.FailedValidations)
            {
                var visible = targetIds.Select(id => fields.FirstOrDefault(f => f.Id == id)).FirstOrDefault(f => f is not null && permissions.CanSee(f) && !outcome.HiddenFieldIds.Contains(f.Id));
                var key = visible?.Key ?? RecordErrorKey;
                errors[key] = [.. errors.GetValueOrDefault(key) ?? [], message.Resolve(rules.Locale.Locale, rules.Locale.Fallbacks)];
            }

        return (values, errors);
    }

    /// <summary>
    /// 第一道鎖對原始請求的檢查：要在帶值（ReferenceFill）等改寫輸入的步驟之前呼叫。lock 帶值在參照沒變時會移除目的欄位的輸入，
    /// 只在 Process 裡檢查就看不到「明確給了不同的值」（審查必修 5）；帶值自己寫進去的變更由 Process 再檢查一次。
    /// </summary>
    public static void RejectFrozenInput(
        Module module, IReadOnlyDictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlySet<string> userIds, FieldTypeRegistry registry, EffectivePermissions permissions,
        IReadOnlyDictionary<long, IReadOnlySet<string>>? validRefKeys, IReadOnlySet<string>? systemKeys, LocaleContext? systemLocale = null) =>
        RejectFrozenChanges(module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active), input, previous,
            registry, permissions, userIds, validRefKeys, systemKeys, systemLocale);

    /// <summary>
    /// 生命週期鎖的第一道（共用主檔設計 §7）：對凍結欄位明確給了和舊值不同的值，整個請求 409；值沒變或沒給就照常通過。
    /// 和狀態機唯讀同層、優先於 systemKeys，所以轉換、事件、整合事件、匯入要寫它時整個動作失敗。
    /// 使用者看不到的欄位不比對：輸入照「沒權限的欄位忽略輸入」處理，回應不因隱藏的舊值而不同（審查必修 1）；系統寫入（systemKeys）照樣檢查。
    /// </summary>
    private static void RejectFrozenChanges(
        IEnumerable<Field> fields, IReadOnlyDictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        FieldTypeRegistry registry, EffectivePermissions permissions, IReadOnlySet<string> userIds,
        IReadOnlyDictionary<long, IReadOnlySet<string>>? validRefKeys, IReadOnlySet<string>? systemKeys, LocaleContext? systemLocale)
    {
        if (permissions.Frozen.Count == 0) return;
        foreach (var field in fields)
        {
            // 公式等計算欄位本來就不收輸入（凍結時另由 ApplyFormulas 跳過），不算「給了值」
            if (FieldRules.IsComputed(field.Type) || !permissions.Frozen.TryGetValue(field.Id, out var owner)
                || !input.TryGetValue(field.Key, out var raw)) continue;
            if (!permissions.CanSee(field) && systemKeys?.Contains(field.Key) != true) continue;
            JsonElement? prev = previous is not null && previous.TryGetValue(field.Key, out var p) ? p : null;
            if (Same(raw, prev)) continue;
            var ctx = new FieldTypeContext(field.Options.Select(o => o.Id).ToHashSet(), field.Options.Select(o => o.Id).ToHashSet(),
                field.Options.ToDictionary(o => o.Id, o => o.Sequence), prev, userIds, validRefKeys?.GetValueOrDefault(field.Id));
            var result = registry.Get(field.Type).Normalize(raw, field, ctx);
            if (result.IsValid && Same(result.Value, prev)) continue;
            throw new FrozenFieldException(field, owner, permissions.CanSee(field), systemLocale);
        }
    }

    private static bool Same(JsonElement? a, JsonElement? b)
    {
        static bool Empty(JsonElement? v) => v is null || v.Value.ValueKind == JsonValueKind.Null;
        if (Empty(a) || Empty(b)) return Empty(a) && Empty(b);
        // 字串比內容：保存的 JSON 會跳脫非 ASCII 與 HTML 敏感字元，請求原文不跳脫（#559）
        if (a!.Value.ValueKind == JsonValueKind.String && b!.Value.ValueKind == JsonValueKind.String) return a.Value.GetString() == b.Value.GetString();
        if (a.Value.ValueKind == JsonValueKind.Array && b!.Value.ValueKind == JsonValueKind.Array) return Domain.FieldTypes.JsonContent.SameArray(a.Value, b.Value);
        return a.Value.GetRawText() == b!.Value.GetRawText();
    }

    /// <summary>
    /// 使用者不能寫、也不是系統填入的欄位，把請求帶的值丟掉。要在帶值、查表、換價之前做：<see cref="Process"/> 本來就忽略這些輸入，
    /// 但那些步驟會拿它當依據算出系統值，偽造的輸入就間接寫得進去。
    /// </summary>
    /// <returns>丟掉了值的欄位 Id：依丟掉的值算出的合法參照集合也要拿掉（見 <see cref="Without"/>），否則會擋到系統帶的值。</returns>
    public static IReadOnlySet<long> DropUnwritable(
        Module module, IDictionary<string, JsonElement?> input, EffectivePermissions permissions, Func<Field, bool> writable,
        IReadOnlySet<string> keep)
    {
        var dropped = new HashSet<long>();
        foreach (var field in module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active))
            if (!keep.Contains(field.Key) && (permissions.Frozen.ContainsKey(field.Id) || !writable(field)) && input.Remove(field.Key))
                dropped.Add(field.Id);
        return dropped;
    }

    /// <summary>
    /// 請求的 manualKeys 只是呼叫端的宣稱：欄位使用者可寫、而且清理後（<see cref="DropUnwritable"/>）的 input 真的帶著手填值才採認，
    /// 否則不可寫欄位列進清單就能擋掉系統帶值。存檔與列試算共用。
    /// </summary>
    public static IReadOnlySet<string> ManualKeysOf(
        Module module, IReadOnlyDictionary<string, JsonElement?> input, Func<Field, bool> writable, IReadOnlySet<string>? claimed) =>
        module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Status == FieldStatus.Active && claimed?.Contains(f.Key) == true && writable(f)
                && input.TryGetValue(f.Key, out var value) && !IsEmpty(value))
            .Select(f => f.Key).ToHashSet();

    public static Dictionary<long, IReadOnlySet<string>> Without(
        IReadOnlyDictionary<long, IReadOnlySet<string>> validRefKeys, IReadOnlySet<long> dropped) =>
        validRefKeys.Where(kv => !dropped.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);

    /// <summary>使用者自己能寫的欄位（不含系統填入）：權限、Config.ReadOnly、規則唯讀、狀態機唯讀狀態（<paramref name="alongStatus"/> 見 <see cref="Process"/>）。</summary>
    public static Func<Field, bool> WritablePredicate(
        Module module, IReadOnlyDictionary<string, JsonElement?>? previous, EffectivePermissions permissions,
        FieldTypeRegistry registry, IReadOnlySet<string> userIds, DateOnly today, IReadOnlySet<string>? alongStatus = null)
    {
        var stored = previous is null ? null : RuleEngine.Evaluate(module, previous, previous, registry, userIds, today);
        var writable = BuildWritable(permissions, stored);
        return f => !FieldRules.IsComputed(f.Type) && !IsWorkflowLocked(module, previous, f, alongStatus: alongStatus) && writable(f);
    }

    private static Func<Field, bool> BuildWritable(EffectivePermissions permissions, RuleOutcome? stored) =>
        f => permissions.CanWrite(f) && !f.Config.ReadOnly && stored?.ReadOnlyFieldIds.Contains(f.Id) != true;

    /// <summary>
    /// 修改一筆處於狀態機唯讀狀態的記錄：除了狀態欄位以外都不能寫。
    /// 例外是入帳後仍可補的註記欄位（fl1 D-05 B'，使用者裁決 2026-12-22）：唯讀但不是取消類的狀態照樣可補；判準只看狀態旗標。
    /// 隨這次合法狀態轉移才必填的欄位（<paramref name="alongStatus"/>，R3）視同狀態變更的一部分，也不鎖。
    /// </summary>
    private static bool IsWorkflowLocked(Module module, IReadOnlyDictionary<string, JsonElement?>? previous, Field f, bool frozen = false,
        IReadOnlySet<string>? alongStatus = null) =>
        previous is not null && f.Id != module.Workflow?.StatusFieldId && alongStatus?.Contains(f.Key) != true
        && (frozen || module.Workflow is { } wf && wf.IsLocked(previous) && !(!wf.IsCancelled(previous) && IsAnnotation(module, f)));

    private static bool IsAnnotation(Module module, Field f) =>
        f.Config.EditableAfterBooking && EventService.EventFactLock.AnnotationKeysOf(module).Contains(f.Key);

    /// <summary>
    /// 依保存值比較差異的鎖（期間鎖定、已記帳的註記判斷）只看使用者能看也能寫的欄位（fl1 審查 P1-01）：看不到、不能寫的輸入之後本來就會被
    /// <see cref="DropUnwritable"/> 丟掉，留著比較會讓回應隨隱藏值不同而能反推它。不認得的鍵與系統填入的鍵照留，交給原本的檢查。
    /// </summary>
    public static IReadOnlyDictionary<string, JsonElement?> PermittedInput(
        Module module, IReadOnlyDictionary<string, JsonElement?> input, EffectivePermissions permissions, IReadOnlySet<string>? systemKeys)
    {
        var fields = module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Key);
        return input.Where(kv => systemKeys?.Contains(kv.Key) == true || !fields.TryGetValue(kv.Key, out var f) || permissions.CanWrite(f))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /// <summary>新增時沒提供值要帶的預設值：DefaultValue、DefaultToday、ParentDefaultFieldId 三者互斥；沒有（或表頭欄位無值）回 null。</summary>
    private static JsonElement? DynamicDefaultOf(Field field, DateOnly today, IReadOnlyDictionary<string, JsonElement?>? parentValues)
    {
        var config = field.Config;
        if (config.DefaultValue is not null) return config.DefaultValue;
        if (config.DefaultToday) return JsonSerializer.SerializeToElement(today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return config.ParentDefaultFieldId is { } id && parentValues?.GetValueOrDefault($"f_{id}") is { } v ? v : null;
    }

    /// <summary>enum 的值是 opt_&lt;id&gt; 字串，multienum 是它們的陣列；其他回空。</summary>
    private static IEnumerable<long> OptionIdsOf(JsonElement? v) => v switch
    {
        { ValueKind: JsonValueKind.String } s => ParseOption(s.GetString()),
        { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).SelectMany(e => ParseOption(e.GetString())),
        _ => []
    };

    private static IEnumerable<long> ParseOption(string? s) =>
        s is not null && s.StartsWith("opt_", StringComparison.Ordinal) && long.TryParse(s.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? [id]
            : [];

    /// <summary>
    /// 依相依順序算出每個啟用中的公式欄位並寫回 values；結果為 null 就移除鍵。凍結的公式（skip）與簽核鎖定要保留的公式（keep）保持最後的值、不重算。
    /// 引用表頭（<c>{$parent.id}</c>，s3c K-03）的公式在 env 沒帶表頭時也保持原值：呼叫端手上沒有表頭，表頭也沒有在這次改。
    /// </summary>
    /// <param name="issues">有給時收集結果空白的原因（欄位鍵 → <see cref="FormulaIssues"/>）。</param>
    public static void ApplyFormulas(Module module, Dictionary<string, JsonElement?> values, FormulaEnv env,
        IReadOnlyDictionary<long, FieldLock>? skip = null, IReadOnlySet<long>? keep = null,
        IReadOnlyDictionary<string, int>? scaleOverrides = null, IDictionary<string, string>? issues = null)
    {
        foreach (var field in FormulaGraph.EvaluationOrder(module))
        {
            if (skip?.ContainsKey(field.Id) == true || keep?.Contains(field.Id) == true) continue;
            if (env.Parent is null && FormulaReferences.HasParent(field.Config.Formula)) continue;
            var node = FormulaParser.Parse(field.Config.Formula, module, env.Parent?.Module).Node;
            var scale = field.Config.ResultType == "date" ? null
                : scaleOverrides is not null && scaleOverrides.TryGetValue(field.Key, out var narrowed) ? narrowed : field.Config.Scale;
            var (result, issue) = node is null ? (null, null) : FormulaEvaluator.EvaluateWithIssue(node, module, values, env, scale);
            if (issue is not null) issues?.TryAdd(field.Key, issue);
            if (result is null) values.Remove(field.Key);
            else values[field.Key] = result;
        }
    }

    private static bool IsEmpty(JsonElement? v) => v is null
        || v.Value.ValueKind == JsonValueKind.Null
        || (v.Value.ValueKind == JsonValueKind.Array && v.Value.GetArrayLength() == 0);

    /// <summary>鍵依 Field.Id 排序（f_&lt;Id&gt;），存檔結果固定。</summary>
    public static string Serialize(IReadOnlyDictionary<string, JsonElement?> values) =>
        JsonSerializer.Serialize(new SortedDictionary<string, JsonElement?>(
            values.ToDictionary(kv => kv.Key, kv => kv.Value), KeyOrder));

    private static readonly Comparer<string> KeyOrder = Comparer<string>.Create((x, y) =>
    {
        var c = IdOf(x).CompareTo(IdOf(y));
        return c != 0 ? c : string.CompareOrdinal(x, y);
    });

    public static Dictionary<string, JsonElement?> Parse(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement?>>(json) ?? [];

    /// <summary>記錄標題：有標題樣板就照樣板組，否則是標題欄位的值；都截到 <see cref="MaxTitleLength"/>。</summary>
    /// <paramref name="lc"/> 是標題樣板裡選項標籤的語系＝系統預設語系（N1；寫進資料庫）；null 為繁中。
    public static string TitleOf(Module module, IReadOnlyDictionary<string, JsonElement?> values, LocaleContext? lc = null)
    {
        if (module.TitleTemplate is not null) return TextCut.Cut(DynamicModules.Domain.Modules.TitleTemplate.Render(module, values, lc), MaxTitleLength);
        var key = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == module.TitleFieldId)?.Key;
        if (key is null || !values.TryGetValue(key, out var v) || v is not { ValueKind: JsonValueKind.String } s)
            return "";
        return TextCut.Cut(s.GetString()!, MaxTitleLength);
    }

    private static long IdOf(string key) =>
        key.StartsWith("f_", StringComparison.Ordinal) && long.TryParse(key.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : long.MaxValue;
}
