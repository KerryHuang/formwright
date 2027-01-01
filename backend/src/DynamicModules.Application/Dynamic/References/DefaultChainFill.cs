using DynamicModules.Domain.Authorization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Modules;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 帶值鏈（Config.DefaultChain，s2f 設計 §8.1）：依序取第一個有值的來源寫進 input，回傳這些系統填入的欄位鍵。語意同 fill 的 default 模式：
/// 快照；新增列、鏈上本模組的參照被設定或改成另一筆、或表頭被 $parent 引用的參照改了時重新求值；
/// 使用者在同一個請求把本欄位改成別的值（和保存值不同）就不覆蓋。來源依使用者對來源模組的有效權限與讀取範圍讀，看不到當成空值；
/// 該層宣告 asSystem 時以系統身分讀（只用在唯讀欄位的系統快照）。
/// 目標是參照欄位時（tx1a §8.3）：每一層求出的值先照本欄位的參照守衛與讀取權驗證，不合法就往下一層；
/// 一層可以是 flagged（目標模組該布林欄位為是、且通過守衛的唯一一筆），也可以是 onCreateOnly（只在新增時求值）；
/// 帶出的參照隨後照常觸發本欄位的 fill（快照稅率、位數）。
/// 在 <see cref="ReferenceFill"/> 之後、RecordValueProcessor.Process 之前呼叫。
/// </summary>
public class DefaultChainFill(
    IModuleRepository modules, IRecordRepository records, IRecordGate gate, LookupReader lookups, LookupCandidates allowed,
    ReferenceValidator refs, ReferenceFill fill, Common.Time.IBusinessTime time, Common.Security.FieldLocks locks)
{
    /// <param name="parentValues">明細列的表頭值（這次存檔後）；表頭模組或不需要時 null。</param>
    /// <param name="changedParentRefIds">這次請求改了值的表頭參照欄位 Id。</param>
    /// <param name="trusted">受信任的系統輸入（請求的 SystemKeys、前一步 fill 寫入的鍵）：之後 RecordValueProcessor 會當成已提供照存，
    /// 「預設今天」判斷沒提供值時要一併算進來。</param>
    /// <param name="reader">收到錯誤的人：查不到的說明只帶他看得到的欄位與值，本欄位看不到就不說明。</param>
    public async Task<IReadOnlySet<string>> ApplyAsync(
        Module module, Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlyDictionary<long, IReadOnlySet<string>> validRefKeys, IReadOnlyDictionary<string, JsonElement?>? parentValues,
        IReadOnlySet<long> changedParentRefIds, Func<Field, bool> userCanWrite, ErrorReader reader, CancellationToken ct,
        Dictionary<string, JsonElement?>? defaults = null, IReadOnlySet<string>? manual = null, IReadOnlySet<string>? trusted = null)
    {
        var systemKeys = new HashSet<string>();
        var chainedRefs = new HashSet<long>();                                   // 這次被鏈帶出或清空的參照欄位：要接著跑 fill
        var chainedKeys = new Dictionary<long, IReadOnlySet<string>>();        // 帶出的參照鍵（已驗證）
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        // 新增時「預設今天」補值的條件同 RecordValueProcessor：沒提供值、且欄位沒凍結（明確送 null 就是空白，不補）
        var frozen = previous is null && fields.Any(f => f.Config.DefaultToday) ? await locks.FrozenAsync(module, ct) : null;
        // 以（來源欄位, 是否系統身分）為鍵：同一次求值以不同身分讀同一個來源欄位時，各自的權限互不沿用（#539）
        var sources = new Dictionary<(long FieldId, bool AsSystem), (Module? Module, DetailAccess? Access)>();
        // 每單位價格要知道選擇欄位的預設值：使用者已填或沒有變動也要算出來
        var wanted = defaults is null ? null : PerUnitPrice.Selectors(module);
        foreach (var field in fields.Where(f => f.Config.DefaultChain is { Count: > 0 }))
        {
            var chain = field.Config.DefaultChain!;
            // onCreateOnly 的層在更新時不求值，也就不會觸發重算；flagged 沒有依賴的本列欄位
            var skip = previous is not null && !chain.Where(l => !l.OnCreateOnly).Any(l => (l.Lookup is { } t ? t.OwnFieldIds().Any(OwnValueChanged)
                    : l.FlaggedFieldId is not null ? false
                    : l.Parent ? changedParentRefIds.Contains(l.RefFieldId) : OwnRefChanged(l.RefFieldId))
                    // 條件欄位改了也重算（s3c K-08）：表頭的條件欄位由明細寫入端放進 changedParentRefIds
                    || l.When is { } w && (w.Parent ? changedParentRefIds.Contains(w.FieldId) : OwnValueChanged(w.FieldId)));
            // 使用者在同一個請求手改了本欄位：不覆蓋（ReferenceFill 的 untouched 判斷）
            skip |= userCanWrite(field) && input.TryGetValue(field.Key, out var typed) && !DefaultChain.IsEmpty(typed)
                && (previous is null || manual?.Contains(field.Key) == true || !Same(typed, previous.GetValueOrDefault(field.Key)));
            var report = wanted?.Contains(field.Id) == true;
            ChainLookupMisses.Clear(input, field.Key);
            if (skip && !report) continue;

            var candidates = new List<JsonElement?>();
            LookupConfig? evaluatedLookup = null;      // 這次求值過的查表項（用來說明查不到）
            var toReference = field is { Type: FieldType.Reference, Config.RefTarget: not null };
            foreach (var link in chain)
            {
                JsonElement? candidate;
                if (link.OnCreateOnly && previous is not null) candidate = null;
                else if (link.When is { } when && !WhenHolds(when)) candidate = null;
                else if (link.Lookup is { } table)
                {
                    candidate = await lookups.ValueAsync(module, field, table, MergedRow(), parentValues, null, ct);
                    if (DefaultChain.IsEmpty(candidate)) evaluatedLookup ??= table;
                }
                else if (link.FlaggedFieldId is { } flagged) candidate = await FlaggedAsync(field, flagged);
                else candidate = await SourceValueAsync(link, RefIdOf(link));
                // 參照的預設值照參照守衛與讀取權驗證（和使用者自己選的一樣）；不合法當成沒有值，往下一層
                if (toReference && !DefaultChain.IsEmpty(candidate) && await ValidKeyAsync(field, candidate!.Value, link.AsSystem) is null)
                    candidate = null;
                candidates.Add(candidate);
            }
            // 本欄位有查表候選時，不在候選內的結果往下一項找；全部不合法就留空
            if (field.Config.Lookup?.LimitsTargets() == true)
                for (var i = 0; i < candidates.Count; i++)
                    if (!await allowed.AllowsAsync(module, field, candidates[i], MergedRow(), parentValues, null, null, ct))
                        candidates[i] = null;
            var resolved = DefaultChain.Resolve(candidates);
            if (report) defaults![field.Key] = resolved;
            if (!skip && DefaultChain.IsEmpty(resolved) && evaluatedLookup is { } missed
                && await MissAsync(field, missed) is { } why) ChainLookupMisses.Add(input, field.Key, why);
            if (skip) { chainedKeys.Remove(field.Id); continue; }
            input[field.Key] = resolved;
            systemKeys.Add(field.Key);
            if (toReference && !Same(resolved, previous?.GetValueOrDefault(field.Key)))
            {
                chainedRefs.Add(field.Id);
                // asSystem 層帶出的參照只驗過守衛、沒套操作者的資料範圍：再以操作者身分驗一次才觸發 fill，
                // 沒過就只寫參照本身、不複製來源的其他欄位（asSystem 的約定是只讀那一個值）
                var winner = candidates.FindIndex(c => !DefaultChain.IsEmpty(c));
                var operatorOk = DefaultChain.IsEmpty(resolved)
                    || winner < 0 || !chain[winner].AsSystem || await ValidKeyAsync(field, resolved!.Value, asSystem: false) is not null;
                if (DefaultChain.IsEmpty(resolved) || !operatorOk) chainedKeys.Remove(field.Id);
                else chainedKeys[field.Id] = new HashSet<string> { KeyOf(resolved)! };
                if (!operatorOk)
                {
                    // txh（主控裁決，tx1a 複審 C）：系統身分帶出的參照在操作者範圍外，不能留著它、也不能讓原本鎖定的快照留舊值：
                    // 參照改成空值，接著的 fill 把鎖定的快照欄位一併清空；必填的參照存檔時被擋，訊息請使用者手選
                    input[field.Key] = null;
                    if (await reader.SeesAsync(field, ct)) ChainLookupMisses.Add(input, field.Key, MessageRef.Of(MessageText.ChainDefaultNotAllowed, field.LabelI18n));
                }
            }
            else chainedKeys.Remove(field.Id);
        }
        // 帶出（或清空）的參照照常觸發本欄位的 fill；參照欄位本身是系統寫的，不看使用者能不能寫
        if (chainedRefs.Count > 0)
            systemKeys.UnionWith(await fill.ApplyAsync(module, input, previous, chainedKeys, f => chainedRefs.Contains(f.Id) || userCanWrite(f), ct, manual,
                onlyFieldIds: chainedRefs, parentValues: parentValues));
        return systemKeys;

        // 條件（s3c K-08）：布林欄位要是明確的 true／false 才和 eq 比，沒有值、null、型別不符都不成立（eq:false 不把未填當否）；
        // 下拉欄位的值要在選項中；判斷不到（拿不到表頭）當不成立
        bool WhenHolds(DefaultChainWhen when)
        {
            var source = when.Parent ? parentValues : MergedRow();
            if (source is null) return false;
            var value = source.GetValueOrDefault($"f_{when.FieldId}");
            if (when.Eq is { } eq) return value is { ValueKind: JsonValueKind.True or JsonValueKind.False } b && (b.ValueKind == JsonValueKind.True) == eq;
            return value is { ValueKind: JsonValueKind.String } s && (when.OptionIds ?? []).Any(o => s.GetString() == $"opt_{o}");
        }
        bool OwnValueChanged(long fieldId) =>
            input.TryGetValue(LookupReader.KeyOfField(fieldId), out var after)
            && Domain.Lookups.LookupMatch.KeyOf(after) != Domain.Lookups.LookupMatch.KeyOf(previous?.GetValueOrDefault(LookupReader.KeyOfField(fieldId)));

        Dictionary<string, JsonElement?> MergedRow()
        {
            var row = previous is null ? new Dictionary<string, JsonElement?>() : new Dictionary<string, JsonElement?>(previous);
            foreach (var (key, value) in input) row[key] = value;
            // 新增時「預設今天」的日期欄位在這一步之後才補值：查表用的單據日期（報價日期等）要先當成今天，否則查不到。
            // 只補 RecordValueProcessor 也會補的（沒提供值、沒凍結；寫不了的欄位帶了值也算沒提供，受信任的系統輸入除外）：
            // 使用者或系統明確送空白時存下的日期是空白，查表也不能用今天；系統送的日期照存，查表也用它
            if (previous is null)
                foreach (var f in fields.Where(f => f.Config.DefaultToday && !(Provided(f) && input.ContainsKey(f.Key)) && frozen?.ContainsKey(f.Id) != true))
                    row[f.Key] = JsonSerializer.SerializeToElement(time.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            return row;
        }

        // 同 RecordValueProcessor 的 Writable：系統寫入的鍵不看使用者能不能寫
        bool Provided(Field f) => userCanWrite(f) || trusted?.Contains(f.Key) == true || systemKeys.Contains(f.Key);

        bool OwnRefChanged(long refFieldId)
        {
            if (fields.FirstOrDefault(f => f.Id == refFieldId) is not { } r || !userCanWrite(r) || !input.TryGetValue(r.Key, out var after)) return false;
            return KeyOf(after) != KeyOf(previous?.GetValueOrDefault(r.Key));
        }

        // 鏈上參照目前指到的記錄 Id：本模組的參照有改就用請求的值（要通過參照驗證），否則用保存值；$parent 用表頭值
        long? RefIdOf(DefaultChainLink link)
        {
            if (link.Parent) return ParseId(KeyOf(parentValues?.GetValueOrDefault($"f_{link.RefFieldId}")));
            if (fields.FirstOrDefault(f => f.Id == link.RefFieldId) is not { } r) return null;
            if (OwnRefChanged(r.Id))
            {
                var key = KeyOf(input[r.Key]);
                // 本欄位前面的鏈剛帶出的參照（例：幣別）已照守衛與讀取權驗過，後面的鏈（匯率讀它的固定匯率）可以用
                var chained = chainedKeys.TryGetValue(r.Id, out var fromChain) && key is not null && fromChain.Contains(key);
                return key is not null && ParseId(key) is { } id
                    && (chained || validRefKeys.TryGetValue(r.Id, out var valid) && valid.Contains(id.ToString()))
                    ? id : null;
            }
            return ParseId(KeyOf(input.TryGetValue(r.Key, out var v) ? v : previous?.GetValueOrDefault(r.Key)));
        }

        // 查表項沒查到的說明：單據日期空白 → LookupDateMissing；其餘（條件值都齊了）→ LookupNotFound；條件有空白（基準值等）不說明。
        // 訊息只帶操作者看得到的值：來源欄位被隱藏、參照的記錄在讀取範圍外時，整則改用不帶值的 LookupNotFoundMasked
        async Task<MessageRef?> MissAsync(Field field, LookupConfig lookup)
        {
            if (!await reader.SeesAsync(field, ct)) return null;       // 看不到本欄位：退回一般必填訊息
            var row = MergedRow();
            var own = await gate.OpenForMessageAsync(module, ct);      // 明細模組的權限來自根表頭
            Module? parentModule = null;
            IModuleView? parent = null;
            if (lookup.Date?.Parent == true || lookup.Match.Any(m => m.EqParent))
            {
                if (ModuleRelations.DetailFieldOf(module)?.Config.RefTarget is { Kind: ReferenceTarget.ModuleKind } pt)
                    parentModule = await modules.GetByKeyAsync(pt.Key, includeChildren: true, ct);
                if (parentModule is not null) parent = await gate.OpenForMessageAsync(parentModule, ct);
            }
            async Task<bool> VisibleAsync(long fieldId, bool onParent)
            {
                var holder = onParent ? parentModule : module;
                return holder?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId) is { } f && (onParent ? parent : own)?.CanSee(f) == true
                    && (onParent ? await reader.SeesRecordAsync(ct) : await reader.SeesAsync(f, ct));
            }

            if (lookup.Date is { } date)
            {
                var dateKey = LookupReader.KeyOfField(date.OnOrBeforeFieldId);
                var onDate = (date.Parent ? parentValues : row)?.GetValueOrDefault(dateKey);
                if (DefaultChain.IsEmpty(onDate))
                {
                    if (!await VisibleAsync(date.OnOrBeforeFieldId, date.Parent)) return null;   // 看不到日期欄位：退回一般必填訊息
                    var holder = date.Parent ? parentModule : module;
                    var dateField = holder?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == date.OnOrBeforeFieldId);
                    return dateField is null ? null : MessageRef.Of(MessageText.LookupDateMissing, dateField.LabelI18n, field.LabelI18n);
                }
            }
            if (LookupReader.Conditions(lookup, row, parentValues, null) is not { } conditions) return null;
            if (await lookups.ModuleAsync(lookup.ModuleId, ct) is not { } source) return null;
            var table = source.NameI18n;
            var shown = new List<string>();
            var masked = false;
            for (var i = 0; i < conditions.Count; i++)
            {
                var (fieldId, value) = conditions[i];
                var match = lookup.Match[i];
                // 條件值的來源是本列或表頭欄位時，操作者要看得到那個欄位；常數與 $self 不是機密
                if (match.EqFieldId is { } originId && !await VisibleAsync(originId, match.EqParent)) { masked = true; break; }
                var matchField = source.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId);
                string? title = null;
                if (matchField?.Type == FieldType.Reference && long.TryParse(value, out var id))
                {
                    // 參照的標題：記錄在操作者的讀取範圍內、且確實是這個欄位指向的模組才顯示
                    // 標題只採範圍判斷那一次查詢的值（#538）；第一次讀取只用來找記錄所屬的模組。決定標題的欄位看不到時也不帶（#538 修正第一輪）
                    var record = await records.GetAsync(id, ct);
                    var recordModule = record is null ? null : await lookups.ModuleAsync(record.ModuleId, ct);
                    // 指向明細時判準同參照標題：要有明細模組自己的讀取授權，只有根表頭的授權不算（vg1 U4）
                    if (recordModule is not null && recordModule.Key == matchField.Config.RefTarget?.Key
                        && await (ModuleRelations.IsDetail(recordModule) ? gate.OpenReferencedAsync(recordModule, false, false, ct) : gate.OpenForMessageAsync(recordModule, ct)) is { } target)
                        title = (await target.ReadAsync(new LocatedRecord(recordModule, record!), ct))?.Title;
                    if (title is null) { masked = true; break; }
                }
                shown.Add(string.IsNullOrEmpty(title) ? value : title);
            }
            if (lookup.Date is { } d && !await VisibleAsync(d.OnOrBeforeFieldId, d.Parent)) masked = true;
            if (masked) return MessageRef.Of(MessageText.LookupNotFoundMasked, field.LabelI18n, table);
            var names = string.Join("／", shown);
            if (lookup.Date is { } d2 && (d2.Parent ? parentValues : row)?.GetValueOrDefault(LookupReader.KeyOfField(d2.OnOrBeforeFieldId)) is { } on)
                return MessageRef.Of(MessageText.LookupNotFound, names, on.ValueKind == JsonValueKind.String ? on.GetString()! : on.ToString(), field.LabelI18n, table);
            return MessageRef.Of(MessageText.LookupNotFoundNoDate, names, field.LabelI18n, table);
        }

        // 本欄位參照的目標模組中，布林欄位為是、而且通過本欄位參照守衛的記錄；剛好一筆才採用，沒有或不只一筆都當成沒有值
        async Task<JsonElement?> FlaggedAsync(Field field, long flaggedFieldId)
        {
            if (field.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } target
                || await modules.GetByKeyAsync(target.Key, includeChildren: true, ct) is not { } targetModule || !targetModule.IsWritable()) return null;
            if (targetModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == flaggedFieldId && f.Status == FieldStatus.Active && f.Type == FieldType.Boolean)
                is not { } flag) return null;
            // 布林欄位的 JSON 文字在 SQLite 是 1、PostgreSQL 是 true
            var flagged = await records.ListWhereValuesInAsync(targetModule.Id, [new FieldValueIn(flag.Key, ["true", "1"])], RecordScope.All, ct);
            var passing = new List<long>();
            foreach (var row in flagged)
            {
                // SQL 的文字比對也會中字串 "1"、"true"：照 JSON 型別再確認一次
                if (RecordValueProcessor.Parse(row.ValuesJson).GetValueOrDefault(flag.Key) is not { ValueKind: JsonValueKind.True }) continue;
                if (await ValidKeyAsync(field, JsonSerializer.SerializeToElement(row.Id), asSystem: true) is not null) passing.Add(row.Id);
                if (passing.Count >= 2) break;   // 兩筆以上一律不帶值，不必再查
            }
            return passing is [var only] ? JsonSerializer.SerializeToElement(only) : null;
        }

        // 參照值通過本欄位的守衛與讀取權（asSystem 時不看使用者的讀取權，只看守衛與記錄存在）；回合法鍵或 null
        async Task<string?> ValidKeyAsync(Field field, JsonElement candidate, bool asSystem)
        {
            if (KeyOf(candidate) is not { } key) return null;
            var valid = await refs.ValidKeysAsync(module, new Dictionary<string, JsonElement?> { [field.Key] = candidate }, null, ct,
                asSystem ? new HashSet<long> { field.Id } : null);
            return valid.TryGetValue(field.Id, out var keys) && keys.Contains(key) ? key : null;
        }

        async Task<JsonElement?> SourceValueAsync(DefaultChainLink link, long? recordId)
        {
            if (recordId is not { } id) return null;
            if (!sources.TryGetValue((link.FieldId, link.AsSystem), out var source))
            {
                var m = await modules.GetByFieldIdAsync(link.FieldId, ct);
                if (m is not null) m = await modules.GetByIdAsync(m.Id, includeChildren: true, ct);
                // 來源是明細或子表時照根表頭授權，列逐層連回未刪除的根表頭（#547）
                var read = m is { Status: ModuleStatus.Active } && !link.AsSystem ? await lookups.ReadAccessAsync(m, ct) : null;
                sources[(link.FieldId, link.AsSystem)] = source = (m, read);
            }
            // asSystem（格式 22）：系統快照，不看操作者的讀取權（看不到品項旗標的人也要帶到正確的快照，否則檢查會 fail open）
            if (source.Module is not { Status: ModuleStatus.Active } sourceModule || !link.AsSystem && source.Access is null) return null;
            var sourcePerms = source.Access?.Perms;
            var from = sourceModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == link.FieldId && f.Status == FieldStatus.Active);
            if (from is null || sourcePerms is not null && !sourcePerms.CanSee(from)) return null;
            // 讀取範圍外（例：Own、他人擁有）當成空值；範圍判斷與取值同一次查詢（#538），不用不帶範圍先讀到的值
            var record = source.Access is not { } access ? await records.GetAsync(id, ct)
                : (await records.ListInScopeAsync(sourceModule.Id, [id], access.Rows, ct)).FirstOrDefault();
            if (record is null || record.DeleteFlag || record.ModuleId != sourceModule.Id) return null;
            return RecordValueProcessor.Parse(record.ValuesJson).GetValueOrDefault(from.Key);
        }
    }

    private static string? KeyOf(JsonElement? v) => v is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } e ? ReferenceHandler.KeyOf(e) : null;

    private static long? ParseId(string? key) =>
        long.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>以值比較（已存的 JSON 會跳脫非 ASCII 字元，不能比原文）。</summary>
    private static bool Same(JsonElement? a, JsonElement? b)
    {
        if (a is not { } x || b is not { } y || x.ValueKind != y.ValueKind) return false;
        return x.ValueKind switch
        {
            JsonValueKind.String => x.GetString() == y.GetString(),
            JsonValueKind.Number => x.GetDecimal() == y.GetDecimal(),
            _ => x.GetRawText() == y.GetRawText()
        };
    }
}
