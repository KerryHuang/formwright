using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Domain.Conversions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>轉換定義的結構驗證（設計器儲存時）；錯誤鍵用 definition.* 路徑。</summary>
public class ConversionValidator(IModuleRepository modules, RequiredTextGuard requiredText, PlanService.PlanMaskGuard planMasks)
{
    public const string BadKey = "轉換代碼只能用小寫英文、數字、連字號，2 到 40 字，英文開頭";

    /// <param name="storedName">修改時資料庫裡的名稱（沒改就不檢查新增的必填語系，§3.5）；新增為 null。</param>
    public async Task<ServiceResult?> ValidateAsync(ConversionInput input, CancellationToken ct, I18nText? storedName = null)
    {
        var errors = new Dictionary<string, MessageRef[]>();
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);

        if (!Regex.IsMatch(input.Key ?? "", ModuleRules.ModuleKeyPattern)) Err("key", BadKey);
        if (requiredText.CheckRef(input.Name, storedName, MessageRef.Of(MessageText.SubjectName)) is { } nameError) Err("name", nameError);
        if (input.Definition is null) return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["definition"] = ["缺少轉換定義"] });

        var source = await modules.GetByKeyAsync(input.SourceModuleKey, includeChildren: true, ct);
        var target = await modules.GetByKeyAsync(input.TargetModuleKey, includeChildren: true, ct);
        if (source is null || target is null) Err("sourceModuleKey", "來源或目標模組不存在");
        else if (!IsDocument(source) || !IsDocument(target) || source.Id == target.Id)
            Err("targetModuleKey", "來源與目標必須是不同的獨立模組，且不是明細模組");
        if (errors.Count > 0 || source is null || target is null) return ServiceResult.Invalid(errors);
        if ((PlanService.PlanRunGuard.Restricted(source, MessageText.PlanSettingConversion, "sourceModuleKey")
            ?? PlanService.PlanRunGuard.Restricted(target, MessageText.PlanSettingConversion, "targetModuleKey")) is { } planRun) return planRun;

        await CheckDefinitionAsync(source, target, input.Definition, errors, ct);
        if (errors.Count > 0) return ServiceResult.Invalid(errors);
        // 分組值會寫進目標表頭，經參照取的也一樣；只看結構已經驗過的定義
        return await planMasks.RejectAsync("definition.lines.groupBy", (input.Definition.Lines?.GroupBy ?? []).Select(k => k.FieldId).OfType<long>(), ct);
    }

    /// <summary>
    /// 執行轉換前重驗已存的定義（設計器存檔之後，追溯欄位可能被停用、或被別的設定佔用）：與存檔時同一套判斷，不複製規則。
    /// 傳入的來源與目標要已載入區塊與欄位。
    /// </summary>
    public async Task<bool> IsDefinitionValidAsync(Module source, Module target, ConversionDefinition definition, CancellationToken ct)
    {
        if (!IsDocument(source) || !IsDocument(target) || source.Id == target.Id) return false;
        var errors = new Dictionary<string, MessageRef[]>();
        await CheckDefinitionAsync(source, target, definition, errors, ct);
        return errors.Count == 0;
    }

    private async Task CheckDefinitionAsync(Module source, Module target, ConversionDefinition def, Dictionary<string, MessageRef[]> errors, CancellationToken ct)
    {
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);
        if (def.SourceStates is { Count: > 0 })
        {
            var states = source.Workflow?.States.Select(s => s.OptionId).ToHashSet() ?? [];
            if (def.SourceStates.Any(s => !states.Contains(s))) Err("definition.sourceStates", "來源狀態必須是來源模組狀態流程裡的狀態");
        }

        var sourceFields = ActiveFields(source);
        var targetFields = ActiveFields(target);
        var traceKeys = new HashSet<long>();

        // 表頭：目標表頭上指向來源的唯讀參照欄位
        var header = def.Header;
        if (header is null)
        {
            Err("definition.header", "缺少表頭設定");
            return;
        }
        var trace = targetFields.GetValueOrDefault(header.SourceFieldId);
        // 明細是可手選的明細追溯（linePick）、且挑選條件比對這個表頭欄位時，表頭追溯也可以手選（s4p3 D-78：手開的單據也要能選來源）：
        // 明細追溯的帳本不比對表頭（TD-05），沒有這條比對，表頭和明細可能指向不同的來源單
        if (trace is not { Type: FieldType.Reference } || trace.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } rt || rt.Key != source.Key
            || trace.Config.Relation == ReferenceRelation.Detail || !(trace.Config.ReadOnly || await HandPickedLinesAsync(def.Lines, source, trace.Id, ct)))
            Err("definition.header.sourceFieldId", "必須是目標表頭上、指向來源模組、設為唯讀的參照欄位");
        else traceKeys.Add(trace.Id); // 表頭追溯欄位是參照欄位，設計器本來就不允許它當帶值的目的欄位
        CheckCopy(header.Copy, sourceFields, targetFields, traceKeys, "definition.header.copy", errors);
        CheckFixedValues(header, targetFields, traceKeys, errors);
        // 表頭一致欄位（s2g2 C-18）：必須是表頭複製的目的欄位、不重複
        if (header.Same is { Count: > 0 } same
            && (same.Distinct().Count() != same.Count || same.Any(id => header.Copy?.All(m => m.To != id) != false)))
            Err("definition.header.same", MessageRef.Of(MessageText.ConversionSameInvalid));

        if (def.Lines is { } lines) await CheckLinesAsync(lines, source, target, traceKeys, errors, ct, header, targetFields);
    }

    /// <summary>
    /// 明細的追溯欄位是指向來源明細、可手選（linePick）的明細追溯參照，而且挑選條件至少一條要求「來源明細的表頭＝本單的 <paramref name="headerTraceId"/>」。
    /// </summary>
    private async Task<bool> HandPickedLinesAsync(ConversionLines? lines, Module source, long headerTraceId, CancellationToken ct)
    {
        if (lines is null) return false;
        var sourceLine = await modules.GetByKeyAsync(lines.SourceModuleKey ?? "", includeChildren: true, ct);
        var targetLine = await modules.GetByKeyAsync(lines.TargetModuleKey ?? "", includeChildren: true, ct);
        if (sourceLine is null || targetLine is null || ModuleRelations.ParentKeyOf(sourceLine) != source.Key) return false;
        return ActiveFields(targetLine).GetValueOrDefault(lines.SourceLineFieldId) is
            { Type: FieldType.Reference, Config: { Relation: ReferenceRelation.LineTrace, LinePick: { } pick, RefTarget: { Kind: ReferenceTarget.ModuleKind } rt } }
            && rt.Key == sourceLine.Key && ModuleRelations.DetailFieldOf(sourceLine) is { } parentRef
            && pick.Match?.Any(m => m.FieldId == parentRef.Id && m.EqFieldId == headerTraceId) == true;
    }

    public async Task<(Module Source, Module Target)> ModulesOfAsync(ConversionInput input, CancellationToken ct) =>
        ((await modules.GetByKeyAsync(input.SourceModuleKey, includeChildren: false, ct))!,
         (await modules.GetByKeyAsync(input.TargetModuleKey, includeChildren: false, ct))!);

    private async Task CheckLinesAsync(ConversionLines lines, Module source, Module target, HashSet<long> traceKeys, Dictionary<string, MessageRef[]> errors, CancellationToken ct,
        ConversionHeader header, Dictionary<long, Field> targetHeaderFields)
    {
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);
        if (!ConversionTolerance.IsValid(lines.TolerancePercent))
            Err("definition.lines.tolerancePercent", MessageRef.Of(MessageText.ConversionToleranceOutOfRange, ConversionTolerance.MaxPercent));
        // 數量上限的時機（s4p3 K-09）：沒寫、always、onConvert；設計器可改
        if (!ConversionLines.IsValidLimit(lines.Limit)) Err("definition.lines.limit", MessageRef.Of(MessageText.ConversionLimitInvalid));
        var sourceLine = await modules.GetByKeyAsync(lines.SourceModuleKey ?? "", includeChildren: true, ct);
        var targetLine = await modules.GetByKeyAsync(lines.TargetModuleKey ?? "", includeChildren: true, ct);
        // 扣量履約欄位（s2e §4.5）：要是來源明細上宣告了 traceTotal 的欄位
        if (lines.FulfillsFieldId is { } fulfills
            && sourceLine?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fulfills)?.Config.TraceTotal is null)
            Err("definition.lines.fulfillsFieldId", MessageRef.Of(MessageText.TraceTotalDesignerLocked));
        if (sourceLine is null || ModuleRelations.ParentKeyOf(sourceLine) != source.Key)
        {
            Err("definition.lines.sourceModuleKey", "必須是來源模組的明細模組");
            return;
        }
        if (targetLine is null || ModuleRelations.ParentKeyOf(targetLine) != target.Key)
        {
            Err("definition.lines.targetModuleKey", "必須是目標模組的明細模組");
            return;
        }
        var from = ActiveFields(sourceLine);
        var to = ActiveFields(targetLine);

        var fillTargets = FillTargets(targetLine);
        // 追溯欄位：唯讀整數，或指向來源明細模組的明細追溯參照（pb1 設計 D-01、D-17）
        var trace = to.GetValueOrDefault(lines.SourceLineFieldId);
        var lineTrace = trace is { Type: FieldType.Reference, Config: { Relation: ReferenceRelation.LineTrace, RefTarget: { Kind: ReferenceTarget.ModuleKind } rt } }
                        && rt.Key == sourceLine.Key;
        // 可手選的明細追溯（linePick）也可以是轉換的追溯欄位（s2g2 C-14）：同一欄兼轉換寫入與手選
        if (trace is null || !(trace.Config.ReadOnly || lineTrace && trace.Config.LinePick is not null) || !(trace.Type == FieldType.Integer || lineTrace))
            Err("definition.lines.sourceLineFieldId", "必須是目標明細上、設為唯讀的整數欄位（存來源明細列的 Id），或指向來源明細模組的明細追溯欄位");
        else if (fillTargets.Contains(trace.Id))
            Err("definition.lines.sourceLineFieldId", FillTargetMessage);
        else traceKeys.Add(trace.Id);

        var qty = lines.Quantity;
        if (qty is null || !from.TryGetValue(qty.From, out var qf) || !to.TryGetValue(qty.To, out var qt)
            || qf.Type is not (FieldType.Integer or FieldType.Decimal) || qt.Type is not (FieldType.Integer or FieldType.Decimal))
            Err("definition.lines.quantity", "數量欄位兩邊都必須是整數或小數欄位");
        else if (qt.Id == lines.SourceLineFieldId)
            Err("definition.lines.quantity", "數量欄位不能和追溯欄位是同一欄");
        else if (fillTargets.Contains(qt.Id))
            Err("definition.lines.quantity", FillTargetMessage);
        else traceKeys.Add(qt.Id);

        CheckCopy(lines.Copy, from, to, traceKeys, "definition.lines.copy", errors);
        if (lines.Where is { } where && !OptionsValid(where, await WhereFieldAsync(where, sourceLine, ct)))
            Err("definition.lines.where", ConversionMessages.WhereInvalid);
        // s3c K-11：anyOf 每條同 where；onEmpty 只收 match、skip。明確送出的 anyOf 至少一條（空陣列不能當成未設定而放行所有列）
        if (lines.AnyOf is { Count: 0 }) Err("definition.lines.anyOf", MessageRef.Of(MessageText.ConversionAnyOfEmpty));
        foreach (var (w, i) in (lines.AnyOf ?? []).Select((w, i) => (w, i)))
            if (!OptionsValid(w, await WhereFieldAsync(w, sourceLine, ct)) || w.Is is not null)
                Err($"definition.lines.anyOf[{i}]", ConversionMessages.WhereInvalid);
        if ((lines.AnyOf ?? []).Prepend(lines.Where).OfType<ConversionLineWhere>()
            .Any(w => w.OnEmpty is not (null or ConversionLineWhere.OnEmptyMatch or ConversionLineWhere.OnEmptySkip)))
            Err("definition.lines.where", ConversionMessages.WhereInvalid);
        // 數字條件只用在挑選清單（ac2r R-01）：轉換明細帶了要拒收，不能默默略過
        if ((lines.AnyOf ?? []).Prepend(lines.Where).OfType<ConversionLineWhere>().Any(w => w.HasComparisonKeys))
            Err("definition.lines.where", ConversionMessages.WhereInvalid);
        if (lines.SubLines is { } sub) await CheckSubLinesAsync(sub, sourceLine, targetLine, errors, ct);
        await CheckGroupAsync(lines, sourceLine, header, targetHeaderFields, errors, ct);
    }

    /// <summary>可以當分組值的欄位型別（K-01）：值可以直接比較、原樣寫進目標。下拉沒有跨模組共用的選項來源，不收。</summary>
    internal static bool IsGroupType(FieldType t) => t is FieldType.Text or FieldType.Integer or FieldType.Date or FieldType.User or FieldType.Reference;

    /// <summary>分組值寫得進目標欄位（D-03）：型別相同；參照要指同一個目標。</summary>
    internal static bool GroupCompatible(Field from, Field to) =>
        from.Type == to.Type && IsGroupType(from.Type) && !FieldRules.IsComputed(to.Type)
        && (from.Type != FieldType.Reference || from.Config.RefTarget == to.Config.RefTarget && to.Config.Relation is null or ReferenceRelation.Lookup);

    /// <summary>
    /// 分組欄位（K-01）：有 via 時同明細條件（一般參照、指向獨立模組、只讀一層），回 via 目標模組的欄位；否則是來源明細自己的欄位。
    /// 不合法（不存在、停用、型別不收）回 null。
    /// </summary>
    internal async Task<Field?> GroupFieldAsync(ConversionGroupKey key, Module sourceLine, CancellationToken ct)
    {
        var owner = sourceLine;
        if (key.ViaFieldId is { } viaId)
        {
            if (ActiveFields(sourceLine).GetValueOrDefault(viaId) is not { } via || !IsWhereVia(via)
                || await modules.GetByKeyAsync(via.Config.RefTarget!.Key, includeChildren: true, ct) is not { } target
                || ModuleRelations.IsDetail(target)) return null;
            owner = target;
        }
        return key.FieldId is { } id && ActiveFields(owner).GetValueOrDefault(id) is { } field && IsGroupType(field.Type) ? field : null;
    }

    /// <summary>
    /// 分組（K-01、D-03）與表頭彙總（D-04）：分組 1～3 項，「每列一組」只能單獨一項；目標是目標表頭啟用中、同型別、不重複、
    /// 不是追溯或固定值的欄位。表頭彙總要有分組，只收 min、max，來源是來源明細的日期或數字欄位，目標同型別、不和分組目標重複。
    /// </summary>
    private async Task CheckGroupAsync(
        ConversionLines lines, Module sourceLine, ConversionHeader header, Dictionary<long, Field> targetFields, Dictionary<string, MessageRef[]> errors, CancellationToken ct)
    {
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);
        var invalid = MessageRef.Of(MessageText.ConversionGroupInvalid, ConversionGrouping.MaxKeys);
        var reserved = (header.Set ?? []).Select(v => v.FieldId).Append(header.SourceFieldId).ToHashSet();
        var used = new HashSet<long>();
        if (lines.GroupBy is { } groupBy)
        {
            var rows = groupBy.Count(k => k?.Row == true);
            if (groupBy.Count is 0 or > ConversionGrouping.MaxKeys || groupBy.Any(k => k is null) || (rows > 0 && groupBy.Count > 1))
                Err("definition.lines.groupBy", invalid);
            else foreach (var key in groupBy)
            {
                if (key.Row == true)
                {
                    if (key.ViaFieldId is not null || key.FieldId is not null || key.To is not null) Err("definition.lines.groupBy", invalid);
                    continue;
                }
                if (key.Row is false || await GroupFieldAsync(key, sourceLine, ct) is not { } from || key.To is not { } toId
                    || !targetFields.TryGetValue(toId, out var to) || reserved.Contains(toId) || !used.Add(toId) || !GroupCompatible(from, to))
                    Err("definition.lines.groupBy", invalid);
            }
        }
        if (lines.HeaderFromLines is not { } aggregates) return;
        var lineFields = ActiveFields(sourceLine);
        if (lines.GroupBy is null || aggregates.Count == 0 || aggregates.Any(a => a is null
                || a.Fn is not (ConversionGrouping.Min or ConversionGrouping.Max)
                || !lineFields.TryGetValue(a.From, out var from) || from.Type is not (FieldType.Date or FieldType.DateTime or FieldType.Integer or FieldType.Decimal)
                || !targetFields.TryGetValue(a.To, out var to) || to.Type != from.Type || reserved.Contains(a.To) || !used.Add(a.To)))
            Err("definition.lines.headerFromLines", MessageRef.Of(MessageText.ConversionHeaderFromLinesInvalid));
    }

    /// <summary>子表複製（D-109）：兩邊各是來源與目標明細的子表；追溯欄位是目標子表上唯讀的整數或指向來源子表的明細追溯，且不在複製目的裡。</summary>
    private async Task CheckSubLinesAsync(ConversionSubLines sub, Module sourceLine, Module targetLine, Dictionary<string, MessageRef[]> errors, CancellationToken ct)
    {
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);
        var sourceSub = await modules.GetByKeyAsync(sub.SourceModuleKey ?? "", includeChildren: true, ct);
        var targetSub = await modules.GetByKeyAsync(sub.TargetModuleKey ?? "", includeChildren: true, ct);
        if (sourceSub is null || targetSub is null || ModuleRelations.ParentKeyOf(sourceSub) != sourceLine.Key || ModuleRelations.ParentKeyOf(targetSub) != targetLine.Key)
        {
            Err("definition.lines.subLines", "子表複製的兩邊必須是來源明細與目標明細各自的子表");
            return;
        }
        var to = ActiveFields(targetSub);
        var protectedTargets = new HashSet<long>();
        if (sub.SourceFieldId is { } traceId)
        {
            var trace = to.GetValueOrDefault(traceId);
            var lineTrace = trace is { Type: FieldType.Reference, Config: { Relation: ReferenceRelation.LineTrace, RefTarget: { Kind: ReferenceTarget.ModuleKind } rt } }
                            && rt.Key == sourceSub.Key;
            if (trace is null || !(trace.Config.ReadOnly || lineTrace && trace.Config.LinePick is not null) || !(trace.Type == FieldType.Integer || lineTrace))
                Err("definition.lines.subLines.sourceFieldId", "必須是目標子表上、設為唯讀的整數欄位，或指向來源子表的明細追溯欄位");
            else protectedTargets.Add(trace.Id);
        }
        CheckCopy(sub.Copy, ActiveFields(sourceSub), to, protectedTargets, "definition.lines.subLines.copy", errors);
        // 數量對應（fix2 N9）：兩邊都是數字欄位、要有追溯欄位，不能和 copy 或追溯欄位寫同一個目的欄位
        if (sub.Quantity is { } q)
        {
            var from = ActiveFields(sourceSub);
            // 已轉量經追溯欄位的索引找（ListByRef），所以追溯欄位要是參照
            if (sub.SourceFieldId is not { } qTrace || to.GetValueOrDefault(qTrace)?.Type != FieldType.Reference
                || !from.TryGetValue(q.From, out var qf) || !to.TryGetValue(q.To, out var qt)
                || qf.Type is not (FieldType.Decimal or FieldType.Integer) || qt.Type is not (FieldType.Decimal or FieldType.Integer)
                || protectedTargets.Contains(q.To) || sub.Copy.Any(m => m.To == q.To))
                Err("definition.lines.subLines.quantity", "數量對應要是來源與目標子表的數字欄位、不與複製欄位重複，且追溯欄位要是指向來源子表的參照");
        }
    }

    /// <summary>
    /// 明細條件的下拉欄位（D-09）：沒有 via 時是來源明細啟用中的下拉欄位；有 via 時 via 是來源明細啟用中、指向獨立模組的一般參照欄位，
    /// 條件欄位是該模組啟用中的下拉欄位（只讀一層）。不合法回 null。
    /// </summary>
    internal async Task<Field?> WhereFieldAsync(ConversionLineWhere where, Module sourceLine, CancellationToken ct)
    {
        var owner = sourceLine;
        if (where.ViaFieldId is { } viaId)
        {
            if (ActiveFields(sourceLine).GetValueOrDefault(viaId) is not { } via || !IsWhereVia(via)
                || await modules.GetByKeyAsync(via.Config.RefTarget!.Key, includeChildren: true, ct) is not { } target
                || ModuleRelations.IsDetail(target)) return null;
            owner = target;
        }
        return ActiveFields(owner).GetValueOrDefault(where.FieldId) is { Type: FieldType.Enum } field ? field : null;
    }

    /// <summary>可以當明細條件 via 的參照欄位：一般參照（不是表頭、不是明細追溯）、指向動態模組。</summary>
    internal static bool IsWhereVia(Field f) =>
        f is { Type: FieldType.Reference, Status: FieldStatus.Active, Config.RefTarget.Kind: ReferenceTarget.ModuleKind }
        && f.Config.Relation is null or ReferenceRelation.Lookup;

    /// <summary>選項至少一個、不重複，都是條件欄位啟用中的選項。</summary>
    private static bool OptionsValid(ConversionLineWhere where, Field? field) =>
        field is not null && where.OptionIds is { Count: > 0 } ids && ids.Distinct().Count() == ids.Count
        && ids.All(id => field.Options.Any(o => o.Id == id && o.Active));

    private static void CheckCopy(
        List<FillMapping>? copy, Dictionary<long, Field> from, Dictionary<long, Field> to, HashSet<long> protectedTargets,
        string path, Dictionary<string, MessageRef[]> errors)
    {
        if (copy is null) return;
        var seen = new HashSet<long>();
        foreach (var m in copy)
        {
            if (!from.TryGetValue(m.From, out var src) || !to.TryGetValue(m.To, out var dst))
            {
                errors.TryAdd(path, ["欄位對應的來源或目的欄位不存在，或未啟用"]);
                return;
            }
            // 明細追溯只有轉換的追溯欄位寫得進去（D-17），別的明細追溯欄位不能當複製目的
            if (!seen.Add(m.To) || protectedTargets.Contains(m.To) || FieldRules.IsComputed(dst.Type) || dst.Config.Relation == ReferenceRelation.LineTrace)
            {
                errors.TryAdd(path, ["目的欄位不能重複，也不能是追溯欄位、數量欄位或系統計算欄位"]);
                return;
            }
            if (!FieldRules.CopyCompatible(src, dst, allowReference: true))
            {
                errors.TryAdd(path, ["來源與目的欄位型別不相容"]);
                return;
            }
        }
    }

    public const string FixedValueMessage = "固定值只能寫入目標表頭啟用中的下拉欄位與它的選項，欄位不能重複，也不能是追溯欄位或複製的目的欄位";

    /// <summary>固定值（共用主檔設計 §4.5 的 header.set）：目標表頭的下拉欄位與它的選項，一個欄位只設一次，不和複製或追溯欄位重疊。</summary>
    private static void CheckFixedValues(
        ConversionHeader header, Dictionary<long, Field> targetFields, HashSet<long> traceKeys, Dictionary<string, MessageRef[]> errors)
    {
        if (header.Set is not { Count: > 0 } set) return;
        var copied = (header.Copy ?? []).Select(m => m.To).ToHashSet();
        var seen = new HashSet<long>();
        foreach (var v in set)
            if (v is null || !targetFields.TryGetValue(v.FieldId, out var field) || field.Type != FieldType.Enum
                || !field.Options.Any(o => o.Id == v.OptionId && o.Active) || !seen.Add(v.FieldId) || traceKeys.Contains(v.FieldId) || copied.Contains(v.FieldId))
            {
                errors.TryAdd("definition.header.set", [FixedValueMessage]);
                return;
            }
    }

    public const string FillTargetMessage ="追溯欄位與數量欄位不能是參照欄位帶值的目的欄位（帶值會蓋掉轉換填的值）";

    /// <summary>啟用中的參照欄位所設定的帶值（任何模式）的目的欄位。</summary>
    private static HashSet<long> FillTargets(Module m) => m.Blocks.SelectMany(b => b.Fields)
        .Where(f => f is { Type: FieldType.Reference, Status: FieldStatus.Active, Config.Fill: not null })
        .SelectMany(f => f.Config.Fill!.Map.Select(x => x.To)).ToHashSet();

    private static bool IsDocument(Module m) => m.Kind == ModuleKind.Standalone && !ModuleRelations.IsDetail(m);

    private static Dictionary<long, Field> ActiveFields(Module m) =>
        m.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
}
