using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 可手選明細追溯的寫入步驟（s2e 設計 §4.3），排在參照驗證與帶值（ReferenceFill）之前。唯讀追溯只宣告 derive 的（s2g1 C-19）只做「沒變時 to 鎖住」：
/// - 追溯欄位有值且改變：先查凍結（有事件事實，或有其他模組的未刪除記錄以一般參照或明細追溯指向本筆 → 409 LineTraceFrozen），
///   再以挑選端點同一個判斷驗證（不符 400 LineTraceNotSelectable；操作者看不到挑選條件時整個請求 403，不論符不符合，vg1 設計 §7.3），
///   最後以系統讀取取追溯列的 from 值寫進每個 to，覆蓋請求送來的值。
/// - 追溯欄位有值且沒變：to 欄位送了和保存值不同的值 → 400 LineTraceDerivedLocked。
/// - 被清空：唯讀的 to 由系統清空，可編輯的保留。
/// 分錄沖銷的鏡像新增（mirror）照抄原分錄，不重驗、不重跑推得。
/// 回傳推得寫入的參照欄位 Id（參照驗證以系統身分判斷它們，不看操作者的 Read）與寫進 input 的系統鍵。
/// </summary>
public class LinePickStep(LinePickSelector selector, IRecordRepository records, IModuleRepository modules, EventService.EventFactLock factLock,
    Common.Security.ISystemIdentity system)
{
    /// <summary>ErrorKey 是錯誤掛的欄位鍵；Conflict 時是 409（凍結），Denied 時是 403（看不到挑選條件，呼叫端要以整個請求回，不降成欄位錯誤），否則 400。</summary>
    public sealed record Outcome(IReadOnlySet<long> DerivedReferenceIds, IReadOnlySet<string> SystemKeys,
        string? ErrorKey = null, MessageRef? Error = null, bool Conflict = false, bool Denied = false)
    {
        public ServiceResult? Result => Error is null ? null : Denied ? ServiceResult.Forbidden(Error) : Conflict ? ServiceResult.Conflict(Error) : ServiceResult.Invalid(ErrorKey!, Error);

        /// <summary>
        /// 因來源欄位操作者讀不到而沒有推得的目的欄位鍵（I-55）。必填照最終值檢查、不套使用者可寫的豁免（s3c5 第四輪複審必修 1）；
        /// 不是系統鍵：請求送來的值照常因唯讀而忽略。
        /// </summary>
        public IReadOnlySet<string> SkippedKeys { get; init; } = new HashSet<string>();
    }

    private static readonly Outcome None = new(new HashSet<long>(), new HashSet<string>());

    /// <param name="reader">收到錯誤的人：錯誤提到的欄位有一個看不到，就改成整筆的通用訊息。</param>
    public async Task<Outcome> ApplyAsync(
        Module module, long? recordId, Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlySet<string>? requestSystemKeys, bool mirror, Func<Field, bool> writable, ErrorReader reader, CancellationToken ct,
        Func<Task<IReadOnlyDictionary<string, JsonElement?>>>? headerOf = null, Func<Field, bool>? canSee = null, IReadOnlySet<string>? operatorKeys = null)
    {
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        var picks = fields.Where(f => f.Type == FieldType.Reference && (f.Config.LinePick is not null || DeriveMaps(f, fields).Count > 0)).ToList();
        if (picks.Count == 0 || mirror) return None;
        var derivedRefs = new HashSet<long>();
        var systemKeys = new HashSet<string>();
        var skipped = new HashSet<string>();
        // 推得失敗時整次回滾（s3c5 第三輪複審必修 1）：前面欄位已寫進 input 的值不能留給後續步驟（試算的公式）讀到
        var snapshot = new Dictionary<string, JsonElement?>(input);
        async Task<Outcome> FailAsync(MessageRef error, Field at, Field? also = null, bool conflict = false)
        {
            var named = await reader.SeesAsync(at, ct) && (also is null || await reader.SeesAsync(also, ct));
            return Fail(named ? at.Key : RecordValueProcessor.RecordErrorKey, named ? error : MessageRef.Of(MessageText.RefParentMismatchHidden), conflict);
        }
        Outcome Fail(string key, MessageRef error, bool conflict = false, bool denied = false)
        {
            input.Clear();
            foreach (var (k, v) in snapshot) input[k] = v;
            return new(new HashSet<long>(), new HashSet<string>(), key, error, conflict, denied);
        }

        foreach (var field in picks)
        {
            var before = KeyIn(previous, field.Key);
            // 追溯欄位對操作者不可寫（權限、唯讀規則、狀態機唯讀）又不是系統寫入：送來的值視同沒送，不推得、不清空（審查 M1）
            var sent = input.TryGetValue(field.Key, out var raw) && (writable(field) || requestSystemKeys?.Contains(field.Key) == true);
            var after = sent ? KeyOf(raw) : before;
            var maps = DeriveMaps(field, fields).Select(m => (m.From, To: fields.FirstOrDefault(f => f.Id == m.To)))
                .Where(m => m.To is not null).ToList();

            if (after == before)
            {
                if (before is null) continue;
                // 規則 2：追溯沒變時 to 鎖住；送回原值或沒送不檢查
                foreach (var (_, to) in maps)
                    if (input.TryGetValue(to!.Key, out var typed) && !Same(typed, previous?.GetValueOrDefault(to.Key)))
                        return await FailAsync(MessageRef.Of(MessageText.LineTraceDerivedLocked, to.LabelI18n, field.LabelI18n), to, field);
                continue;
            }

            // 沒有 linePick 的唯讀追溯只鎖不推得（s2g1 C-19）：值由轉換寫入
            if (field.Config.LinePick is null) continue;

            if (recordId is { } id && await FrozenAsync(module, id, previous, ct))
                return await FailAsync(MessageRef.Of(MessageText.LineTraceFrozen, field.LabelI18n), field, conflict: true);

            if (after is null)
            {
                // 規則 3：唯讀的 to 隨追溯清空，可編輯的保留
                foreach (var (_, to) in maps.Where(m => m.To!.Config.ReadOnly))
                {
                    input[to!.Key] = null;
                    systemKeys.Add(to.Key);
                }
                continue;
            }

            // 略過唯讀的鍵不等於系統產生的值：人送來的（簽核人改可編輯欄位）照送的人判斷（vg1 設計 §7.3）
            var asSystem = requestSystemKeys?.Contains(field.Key) == true && operatorKeys?.Contains(field.Key) != true;
            var mine = await MatchValuesAsync(field, fields, input, previous, headerOf);
            var (picked, denied) = long.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var lineId)
                ? await selector.SelectableAsync(field, lineId, asSystem, ct, mine) : (null, false);
            if (denied) return Fail(field.Key, MessageRef.Of(MessageText.LinePickConditionHidden), denied: true);
            if (picked is null) return await FailAsync(MessageRef.Of(MessageText.LineTraceNotSelectable, field.LabelI18n), field);

            // 規則 1：追溯列的值覆蓋送來的 to；from 不是啟用中的欄位時 fail closed。
            // 值沿用挑選判斷那一次讀到的（#539 修正第一輪）：非系統身分時是帶範圍的查詢，判斷之後再讀會讀到移出範圍後的新值
            var lineModule = await modules.GetByKeyAsync(field.Config.RefTarget!.Key, includeChildren: true, ct);
            var values = lineModule is null ? null : picked.Values;
            LinePickScope? readerScope = null;
            foreach (var (fromId, to) in maps)
            {
                var from = lineModule?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fromId);
                if (from is not { Status: FieldStatus.Active } || values is null)
                    return await FailAsync(MessageRef.Of(MessageText.LineTraceDeriveBroken, field.LabelI18n,
                        // 系統身分時不帶來源模組的欄位名稱：收到錯誤的人不一定讀得到那個模組
                        (object?)(system.Active ? null : from?.LabelI18n) ?? fromId.ToString(CultureInfo.InvariantCulture)), field);
                // 使用者互動的挑選（s3c5 第三輪複審必修 2、I-55）：來源欄位操作者讀不到、目的欄位他看得到的那一對不複製，和試算遮罩一致；
                // 目的欄位他也看不到的照常推得（不外露，系統快照照樣可用）。系統寫入（requestSystemKeys 帶追溯欄位）不受影響
                if (!asSystem && !system.Active && canSee is not null && canSee(to!))
                {
                    readerScope ??= await selector.ScopeAsync(field, asSystem: false, ct);
                    if (!SourceReadable(readerScope, fromId))
                    {
                        skipped.Add(to!.Key);
                        // 人自己送的唯讀目的欄位值也不留（和一般存檔相同）：它在可略過唯讀的鍵裡，後面的唯讀檢查不會丟掉
                        if (operatorKeys?.Contains(to.Key) == true && !writable(to)) input.Remove(to.Key);
                        continue;
                    }
                }
                input[to!.Key] = values.TryGetValue(from.Key, out var v) ? v : null;
                systemKeys.Add(to.Key);
                if (to.Type == FieldType.Reference) derivedRefs.Add(to.Id);
            }
        }
        return new Outcome(derivedRefs, systemKeys) { SkippedKeys = skipped };
    }

    /// <summary>
    /// 試算用（s3c5 複審必修 3）：這次推得寫入的鍵裡，來源欄位操作者讀不到的（追溯目標模組無 Read、標題看不到，或來源欄位隱藏）。
    /// 試算回應不帶這些值，也不讓它們進公式。目的欄位操作者看得到的，<see cref="ApplyAsync"/> 帶 canSee 時已不推得（存檔與試算同一條，I-55）；這裡另外擋目的欄位隱藏的那些。資料範圍由挑選判斷（非系統身分）先擋。
    /// </summary>
    public async Task<IReadOnlySet<string>> UnreadableDerivedAsync(Module module, IReadOnlySet<string> derivedKeys, CancellationToken ct)
    {
        var hidden = new HashSet<string>();
        if (derivedKeys.Count == 0) return hidden;
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        foreach (var field in fields.Where(f => f.Type == FieldType.Reference && f.Config.LinePick is not null))
        {
            var maps = DeriveMaps(field, fields).Select(m => (m.From, To: fields.FirstOrDefault(f => f.Id == m.To)))
                .Where(m => m.To is not null && derivedKeys.Contains(m.To.Key)).ToList();
            if (maps.Count == 0) continue;
            var scope = await selector.ScopeAsync(field, asSystem: false, ct);
            foreach (var (fromId, to) in maps)
                if (!SourceReadable(scope, fromId)) hidden.Add(to!.Key);
        }
        return hidden;
    }

    /// <summary>操作者讀得到追溯來源的這個欄位：挑選範圍以非系統身分取得、有來源模組的權限且欄位可見；判斷不到一律讀不到（fail closed）。</summary>
    private static bool SourceReadable(LinePickScope? scope, long fromId) =>
        scope?.LinePerms is { } perms && scope.LineModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fromId) is { } from && perms.CanSee(from);

    /// <summary>
    /// 規則 2 的第二道：<see cref="ApplyAsync"/> 只看得到請求送來的值，帶值鏈、查表之後還會改寫 to，所以全部算完後拿最終值和保存值再比一次。
    /// 系統寫入（轉換、沖銷鏡像）不擋；已有錯誤的欄位不覆蓋。
    /// </summary>
    public static async Task CheckDerivedUnchangedAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?>? previous, IReadOnlyDictionary<string, JsonElement?> values,
        IReadOnlySet<string>? requestSystemKeys, bool mirror, ErrorReader reader, Func<MessageRef, string> text, Dictionary<string, string[]> errors, CancellationToken ct)
    {
        if (previous is null || mirror) return;
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        foreach (var field in fields.Where(f => f.Type == FieldType.Reference && DeriveMaps(f, fields).Count > 0))
        {
            var before = KeyIn(previous, field.Key);
            if (before is null || KeyIn(values, field.Key) != before) continue;
            foreach (var map in DeriveMaps(field, fields))
            {
                if (fields.FirstOrDefault(f => f.Id == map.To) is not { } to) continue;
                if (requestSystemKeys?.Contains(to.Key) == true || errors.ContainsKey(to.Key)
                    || Same(values.GetValueOrDefault(to.Key), previous.GetValueOrDefault(to.Key))) continue;
                if (await reader.SeesAsync(to, ct) && await reader.SeesAsync(field, ct))
                    errors[to.Key] = [text(MessageRef.Of(MessageText.LineTraceDerivedLocked, to.LabelI18n, field.LabelI18n))];
                else errors.TryAdd(RecordValueProcessor.RecordErrorKey, [text(MessageRef.Of(MessageText.RefParentMismatchHidden))]);
            }
        }
    }

    /// <summary>
    /// 追溯欄位的推得對應：自己的 derive，加上同模組宣告 derivedFrom 指向它的欄位（s2g2：整合欄位隨套件追溯推得，To 是那個欄位）。
    /// </summary>
    public static List<FillMapping> DeriveMaps(Field trace, IEnumerable<Field> moduleFields) =>
        (trace.Config.Derive ?? [])
            .Concat(moduleFields.Where(f => f.Config.DerivedFrom is { } d && d.TraceFieldId == trace.Id).Select(f => new FillMapping(f.Config.DerivedFrom!.FieldId, f.Id)))
            .ToList();

    /// <summary>
    /// match（s3c K-07）本單這邊的值：本模組欄位取這次送來的值（沒送取保存值），其他是表頭欄位、取表頭這次的值；
    /// 拿不到表頭時沒有值（不符合，fail closed）。
    /// </summary>
    private static async Task<IReadOnlyDictionary<long, string?>?> MatchValuesAsync(Field field, List<Field> fields,
        Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        Func<Task<IReadOnlyDictionary<string, JsonElement?>>>? headerOf)
    {
        if (field.Config.LinePick?.Match is not { Count: > 0 } match) return null;
        IReadOnlyDictionary<string, JsonElement?>? header = null;
        var result = new Dictionary<long, string?>();
        foreach (var m in match)
        {
            if (fields.FirstOrDefault(f => f.Id == m.EqFieldId) is { } own)
                result[m.EqFieldId] = LinePickSelector.MatchKey(input.TryGetValue(own.Key, out var sent) ? sent : previous?.GetValueOrDefault(own.Key));
            else
            {
                header ??= headerOf is null ? new Dictionary<string, JsonElement?>() : await headerOf();
                result[m.EqFieldId] = LinePickSelector.MatchKey(header.GetValueOrDefault($"f_{m.EqFieldId}"));
            }
        }
        return result;
    }

    /// <summary>
    /// #516：表頭的 match 依據欄位（linePick.match 的 eq 指向表頭）這次改成另一個值，存檔後的每一列已挑好的追溯都要仍然符合，
    /// 否則錯誤掛在表頭那個欄位（400）。只改表頭、不送明細的請求一樣檢查（列取自存檔後的完整明細）。
    /// 表頭欄位與明細的追溯欄位有一個看不到，就改成整筆的通用訊息。
    /// </summary>
    public async Task AddHeaderMatchErrorsAsync(Module header, IReadOnlyDictionary<string, JsonElement?> values,
        IReadOnlyDictionary<string, JsonElement?> previous, IEnumerable<DetailSet> sets, ErrorReader reader, Func<MessageRef, string> text,
        Dictionary<string, string[]> errors, CancellationToken ct)
    {
        var headerFields = header.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        foreach (var set in sets)
        {
            var own = set.Child.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
            foreach (var field in own.Where(f => f.Type == FieldType.Reference && f.Config.LinePick?.Match is { Count: > 0 }))
            {
                var match = field.Config.LinePick!.Match!;
                // 清空不擋（例：清空來源單據存檔再選回，以更新記下的快照）：沒有值就挑不了新列，存檔後的其他檢查照常把關
                var changed = match.Select(m => headerFields.GetValueOrDefault(m.EqFieldId)).OfType<Field>()
                    .FirstOrDefault(h => LinePickSelector.MatchKey(values.GetValueOrDefault(h.Key)) is { } now
                        && now != LinePickSelector.MatchKey(previous.GetValueOrDefault(h.Key)));
                if (changed is null || errors.ContainsKey(changed.Key)) continue;
                foreach (var row in set.FinalRows())
                {
                    if (KeyIn(row, field.Key) is not { } key || !long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var lineId)) continue;
                    var mine = match.ToDictionary(m => m.EqFieldId, m => LinePickSelector.MatchKey(
                        headerFields.TryGetValue(m.EqFieldId, out var h) ? values.GetValueOrDefault(h.Key)
                        : own.FirstOrDefault(f => f.Id == m.EqFieldId) is { } o ? row.GetValueOrDefault(o.Key) : null));
                    if (await selector.MatchesAsync(field, lineId, mine, ct)) continue;
                    if (await reader.SeesAsync(changed, ct) && await set.Reader.SeesAsync(field, ct))
                        errors[changed.Key] = [text(MessageRef.Of(MessageText.LinePickHeaderMismatch, changed.LabelI18n, field.LabelI18n))];
                    else errors.TryAdd(RecordValueProcessor.RecordErrorKey, [text(MessageRef.Of(MessageText.RefParentMismatchHidden))]);
                    break;
                }
            }
        }
    }

    /// <summary>凍結（T-13）：有事件事實，或有其他模組的未刪除記錄以一般參照或明細追溯指向本筆（明細關係不算）。</summary>
    private async Task<bool> FrozenAsync(Module module, long recordId, IReadOnlyDictionary<string, JsonElement?>? previous, CancellationToken ct)
    {
        // 變更中的記錄不算有事實（s2f §4.3）；被其他記錄參照照樣凍結
        if (!AmendService.AmendGate.IsAmending(module.Workflow, previous) && await factLock.IsFrozenAsync(recordId, ct)) return true;
        foreach (var (source, field) in await modules.ListIncomingReferenceFieldsAsync(module.Key, ct))
        {
            if (source.Id == module.Id || field.Config.Relation == ReferenceRelation.Detail) continue;
            if ((await records.ListByRefAsync(field.Id, recordId.ToString(CultureInfo.InvariantCulture), ct)).Count > 0) return true;
        }
        return false;
    }

    private static string? KeyIn(IReadOnlyDictionary<string, JsonElement?>? values, string key) =>
        values is not null && values.TryGetValue(key, out var v) ? KeyOf(v) : null;

    private static string? KeyOf(JsonElement? v) =>
        v is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } e && ReferenceHandler.KeyOf(e) is { Length: > 0 } k
            ? (long.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n.ToString(CultureInfo.InvariantCulture) : k)
            : null;

    private static bool Same(JsonElement? a, JsonElement? b)
    {
        static bool Empty(JsonElement? v) => v is null || v.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            || v.Value.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(v.Value.GetString());
        if (Empty(a) || Empty(b)) return Empty(a) && Empty(b);
        var x = a!.Value; var y = b!.Value;
        if (ReferenceHandler.KeyOf(x) is { } kx && ReferenceHandler.KeyOf(y) is { } ky) return KeyOf(x) == KeyOf(y);
        if (x.ValueKind == JsonValueKind.Number && y.ValueKind == JsonValueKind.Number) return x.GetDecimal() == y.GetDecimal();
        if (x.ValueKind == JsonValueKind.String && y.ValueKind == JsonValueKind.String) return x.GetString() == y.GetString();
        return x.GetRawText() == y.GetRawText();
    }
}
