using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rollups;
using DynamicModules.Domain.Rules;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>明細列的一筆變更。Before 為 null 是新增（Record 在寫入後才有值）；After 為 null 是刪除。</summary>
public sealed class DetailRowChange(Record? record, IReadOnlyDictionary<string, JsonElement?>? before, Dictionary<string, JsonElement?>? after)
{
    public Record? Record { get; internal set; } = record;
    public IReadOnlyDictionary<string, JsonElement?>? Before { get; } = before;
    public Dictionary<string, JsonElement?>? After { get; } = after;

    /// <summary>履約欄位的人工輸入（欄位 Id → 輸入值，s2e §4.4）：和保存值不同才有；寫入後交給 <see cref="TraceService.TraceTotalInputs"/>。</summary>
    public Dictionary<long, decimal>? TraceInputs { get; init; }

    /// <summary>值由系統填入的欄位鍵（單據轉換）：這些履約輸入不算人工輸入。</summary>
    public IReadOnlySet<string>? SystemKeys { get; init; }

    /// <summary>這一列的子表（s2g5 C-05）：明細模組有自己的明細時才有；列寫入（有 Id）之後才套用。</summary>
    public DetailPlan? Sub { get; set; }
}

/// <summary>一個啟用中的明細模組：Existing 是寫入前資料庫裡這張表頭的未刪除列，Changes 是這次請求的變更（依請求順序）。</summary>
public sealed record DetailSet(
    Module Child, Field ParentField, EffectivePermissions Permissions, IReadOnlyList<Record> Existing, List<DetailRowChange> Changes)
{
    /// <summary>收到錯誤的人對這個明細模組看得到什麼（新增的列、整個明細的說明用；已存的列各自判斷）。</summary>
    public required ErrorReader Reader { get; init; }

    /// <summary>這次存檔後的完整明細列：已存的列合併本次變更、扣掉刪除的列、加上新列。</summary>
    public List<IReadOnlyDictionary<string, JsonElement?>> FinalRows()
    {
        var changed = Changes.Where(c => c.Before is not null).Select(c => c.Record!.Id).ToHashSet();
        return
        [
            .. Existing.Where(r => !changed.Contains(r.Id)).Select(r => RecordValueProcessor.Parse(r.ValuesJson)),
            .. Changes.Where(c => c.After is not null).Select(c => c.After!)
        ];
    }
}

public sealed class DetailPlan
{
    /// <summary>整個請求要直接回的結果（403、409）；有值時其他屬性不完整。</summary>
    public ServiceResult? Failure { get; init; }
    /// <summary>已加上 details.{childKey}[{i}]. 前綴的錯誤。</summary>
    public Dictionary<string, string[]> Errors { get; } = [];
    /// <summary>表頭上來源是明細欄位的彙總欄位，依這次存檔後的明細算出；null 表示沒有值。</summary>
    public Dictionary<string, JsonElement?> RollupValues { get; } = [];
    public List<DetailSet> Sets { get; } = [];
}

/// <summary>表頭存檔裡的明細（已定決策 3、4）：Prepare 收集錯誤並算出彙總，不寫入任何東西；Apply 在表頭有 Id 之後寫入。</summary>
public class DetailWriter(
    IModuleRepository modules, IRecordRepository records, INumberSequenceRepository sequences, FieldTypeRegistry registry,
    IDynamicAccessGuard guard, ReferenceValidator refs, ReferenceFill fill, ICurrentUser user, IBusinessTime time, RecordHistoryWriter history,
    RequestLocale locale, IPolicyReader policies, IMessageCatalog messages, LinePickStep linePick,
    TraceService.TraceTotalInputs traceInputs, DefaultChainFill chainFill, LookupFill lookupFill, LookupCandidateCheck lookupCandidates, ScaleFromResolver scales, ScaleFromCheck scaleCheck, ErrorAudience audience, PerUnitPrice perUnit,
    SubLineAutoFill autoFill, IUnitOfWork uow, WorkCalendarService.FormulaEnvSource envs, PlanService.PlanWritePermit planPermit)
{

    /// <param name="parentRecord">null 表示新增表頭（沒有既有列）。</param>
    /// <param name="headerValues">算出表頭這次存檔後的值（ParentDefault、依表頭的上層過濾用）；需要時才呼叫，最多一次。</param>
    /// <param name="action">新增表頭用 Add、編輯表頭用 Edit；明細列的權限沿用表頭的這個動作。</param>
    /// <param name="headerPermissions">
    /// 呼叫端對<b>表頭</b>的有效權限（新增用 Add、修改用 Edit 那次授權的結果）：帶表頭的值只取呼叫端看得到的表頭欄位，
    /// 看不到的明細欄位得到空值（權限軸設計 M6）。不能拿迴圈裡的明細權限代替。
    /// </param>
    /// <param name="keepComputedRows">表頭在簽核鎖定、而且明細列一起鎖（設計 §9.3）：既有列的公式與彙總欄位保留舊值，不隨目前公式重算。</param>
    /// <param name="mirroredHeader">
    /// 沖銷時表頭照原分錄鏡像的欄位鍵，各列的 SystemKeys 同樣是鏡像值（上層過濾見 <see cref="ReferenceValidator.MismatchesAsync"/>）；其他情況 null。
    /// </param>
    /// <param name="reader">收到錯誤的人對表頭看得到什麼；沒給時依 <paramref name="headerPermissions"/> 與目前身分判斷（<see cref="ErrorAudience"/>）。</param>
    public async Task<DetailPlan> PrepareAsync(
        Module parent, Record? parentRecord, PermissionAction action,
        IReadOnlyDictionary<string, List<DetailRowInput>>? details, EffectivePermissions headerPermissions, CancellationToken ct,
        Func<Task<IReadOnlyDictionary<string, JsonElement?>>>? headerValues = null, bool keepComputedRows = false,
        IReadOnlySet<string>? mirroredHeader = null, ErrorReader? reader = null)
    {
        // 子表（s2g5 C-05）最多兩層：表頭本身是子表時不再往下（驗證器已擋，這裡是第二道）
        if (ModuleRelations.IsDetail(parent) && await ParentOfDetailIsDetailAsync(parent, ct))
            return new DetailPlan();
        var plan = new DetailPlan();
        reader ??= audience.Of(parent, parentRecord, headerPermissions);
        // 寫入只認 Active 的明細模組；Closed 的明細（不會與 Active 表頭並存）一律當成不存在
        var children = (await ReadableDetailModulesAsync(modules, parent, ct)).Where(c => c.IsWritable()).ToList();
        foreach (var key in (details?.Keys ?? Enumerable.Empty<string>()).Where(k => children.All(c => c.Key != k)))
            plan.Errors[$"details.{key}"] = [messages.Get(locale.Current, MessageText.UnknownDetail)];

        var userIds = await modules.ListUserIdsAsync(ct);
        IReadOnlyDictionary<string, JsonElement?>? saved = null, header = null;
        async Task<IReadOnlyDictionary<string, JsonElement?>> SavedHeaderAsync() => saved ??= await headerValues!();
        async Task<IReadOnlyDictionary<string, JsonElement?>> HeaderOnceAsync()
        {
            if (header is not null) return header;
            var active = parent.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active && headerPermissions.CanSee(f))
                .Select(f => f.Key).ToHashSet();
            return header = (await SavedHeaderAsync()).Where(kv => active.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        }
        foreach (var child in children)
        {
            var access = await guard.AuthorizeDetailAsync(parent, child, action, ct);
            if (access.Permissions is not { } perms) return new DetailPlan { Failure = access.Denied };
            var parentField = ModuleRelations.DetailFieldOf(child)!;
            var existing = parentRecord is null ? [] : await records.ListByRefAsync(parentField.Id, parentRecord.Id.ToString(), ct);
            var set = new DetailSet(child, parentField, perms, existing, []) { Reader = audience.Of(child, null, perms, reader) };
            var needsHeader = child.Blocks.SelectMany(b => b.Fields).Any(f => f.Config.ParentDefaultFieldId is not null);
            // 帶值鏈引用表頭參照（$parent，s2f §8.1）：表頭的這些參照這次改了，沒送上來的既有列也重新求值（系統寫入）
            var parentLinks = child.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active)
                .SelectMany(f => f.Config.DefaultChain ?? []).SelectMany(l => (l.Parent ? [l.RefFieldId] : Array.Empty<long>())
                    .Concat(l.When is { Parent: true } w ? [w.FieldId] : [])).ToHashSet();   // 表頭的條件欄位（s3c K-08）同樣觸發重算
            IReadOnlyDictionary<string, JsonElement?>? chainHeader = null;
            var changedParentRefs = new HashSet<long>();
            if (parentLinks.Count > 0 && headerValues is not null)
            {
                chainHeader = await HeaderOnceAsync();
                if (parentRecord is not null)
                {
                    var headerBefore = RecordValueProcessor.Parse(parentRecord.ValuesJson);
                    var headerAfter = await SavedHeaderAsync();
                    changedParentRefs.UnionWith(parentLinks.Where(id =>
                        RefKey(headerBefore.GetValueOrDefault($"f_{id}")) != RefKey(headerAfter.GetValueOrDefault($"f_{id}"))));
                }
            }

            // 查表條件引用表頭（$parent）：求值要用表頭這次的值；表頭改了不回頭重算既有列（快照）
            if (chainHeader is null && headerValues is not null && child.Blocks.SelectMany(b => b.Fields)
                    .Where(f => f.Status == FieldStatus.Active)
                    .SelectMany(f => (f.Config.DefaultChain ?? []).Select(l => l.Lookup).Append(f.Config.Lookup))
                    .Any(l => l is not null && (l.Match.Any(m => m.EqParent) || l.Date is { Parent: true })))
                chainHeader = await HeaderOnceAsync();
            // 帶值換算（tx1a §8.5）的因數在表頭（$parent）：換算要用表頭這次的值
            if (chainHeader is null && headerValues is not null && child.Blocks.SelectMany(b => b.Fields)
                    .Where(f => f.Status == FieldStatus.Active)
                    .Any(f => f.Config.Fill?.Map.Any(m => m.Convert is { } c && (c.Multiply?.Parent == true || c.Divide?.Parent == true)) == true))
                chainHeader = await HeaderOnceAsync();

            var scaleHeader = headerValues is not null && child.Blocks.SelectMany(b => b.Fields)
                .Any(f => f.Status == FieldStatus.Active && f.Config.ScaleFrom is { Parent: true })
                ? await SavedHeaderAsync() : null;
            // 位數來源經表頭參照（$parent.<參照>，s2g5 R9）：那個參照這次改了，完整的最終列（含沒送上來的既有列）都重驗位數（fix2 N8）
            var scaleParentRefs = child.Blocks.SelectMany(b => b.Fields)
                .Where(f => f.Status == FieldStatus.Active && f.Config.ScaleFrom is { Parent: true, Via.Count: > 0 })
                .Select(f => f.Config.ScaleFrom!.Via![0]).ToHashSet();
            if (scaleParentRefs.Count > 0 && headerValues is not null && parentRecord is not null)
            {
                var scaleBefore = RecordValueProcessor.Parse(parentRecord.ValuesJson);
                var scaleAfter = await SavedHeaderAsync();
                changedParentRefs.UnionWith(scaleParentRefs.Where(id =>
                    RefKey(scaleBefore.GetValueOrDefault($"f_{id}")) != RefKey(scaleAfter.GetValueOrDefault($"f_{id}"))));
            }

            // 明細公式引用表頭（{$parent.id}，s3c K-03）：用表頭這次存檔後的值求值；引用的表頭欄位這次改了，沒送上來的既有列也重算
            var formulaParentRefs = child.Blocks.SelectMany(b => b.Fields)
                .Where(f => f is { Type: FieldType.Formula, Status: FieldStatus.Active }).SelectMany(FormulaGraph.ParentRefsOf).ToHashSet();
            FormulaParent? formulaParent = null;
            var formulaParentChanged = false;
            if (formulaParentRefs.Count > 0 && headerValues is not null)
            {
                var headerAfter = await SavedHeaderAsync();
                formulaParent = new FormulaParent(parent, headerAfter);
                if (parentRecord is not null)
                {
                    var headerBefore = RecordValueProcessor.Parse(parentRecord.ValuesJson);
                    formulaParentChanged = parent.Blocks.SelectMany(b => b.Fields).Where(f => formulaParentRefs.Contains(f.Id))
                        .Any(f => RawOf(headerBefore.GetValueOrDefault(f.Key)) != RawOf(headerAfter.GetValueOrDefault(f.Key)));
                }
            }

            var rows = details?.GetValueOrDefault(child.Key) ?? [];
            if (changedParentRefs.Count > 0 || formulaParentChanged)
            {
                var sentIds = rows.Where(r => r.Id is not null).Select(r => r.Id!.Value).ToHashSet();
                rows = [.. rows, .. existing.Where(r => !sentIds.Contains(r.Id)).Select(r => new DetailRowInput(r.Id, [], r.RowVersion))];
            }
            // 依表頭過濾的上層比對是伺服器內部的事：用沒有依欄位權限過濾的表頭值
            HeaderState? headerState = null;
            if (headerValues is not null && rows.Count + existing.Count > 0
                && child.Blocks.SelectMany(b => b.Fields).Any(f => f.Config.ParentFilter is { OnHeader: true }))
                headerState = new HeaderState(parent, reader, await SavedHeaderAsync(),
                    parentRecord is null ? null : RecordValueProcessor.Parse(parentRecord.ValuesJson), mirroredHeader);
            for (var i = 0; i < rows.Count; i++)
                if (await PrepareRowAsync(set, rows[i], $"details.{child.Key}[{i}].", parentRecord, userIds, plan.Errors, ct,
                        needsHeader && rows[i].Id is null && headerValues is not null ? await HeaderOnceAsync() : null, keepComputedRows,
                        headerState, mirroredHeader is not null, chainHeader, changedParentRefs, scaleHeader, action,
                        headerValues is null ? null : SavedHeaderAsync, formulaParent) is { } rowFailure)
                    return new DetailPlan { Failure = rowFailure };

            // 表頭的上層改了：這次沒送上來的既有列一樣要屬於新的上層
            if (headerState is not null)
            {
                var sent = rows.Where(r => r.Id is not null).Select(r => r.Id!.Value).ToHashSet();
                var broken = new List<string>();
                foreach (var row in existing.Where(r => !sent.Contains(r.Id)))
                {
                    var values = RecordValueProcessor.Parse(row.ValuesJson);
                    broken.AddRange((await refs.ParentErrorsAsync(child, values, values, audience.Of(child, row, perms), headerState, ct)).Select(e => e.Message));
                }
                if (broken.Count > 0) plan.Errors[$"details.{child.Key}"] = broken.Distinct().ToArray();
            }

            var after = existing.Count + set.Changes.Count(c => c.Before is null) - set.Changes.Count(c => c.After is null);
            // 政策 A23（覆寫設在明細模組上）：調低後只擋這次比原本多的存檔（§3.5）
            var maxRows = await policies.IntAsync(PolicyCatalog.RecordMaxDetailRows, child.Id, ct);
            // 計畫寫自己的結果明細不受限（s4p4 D-58）：那個上限管的是人填的單據；豁免只給持有寫入許可的那次新增
            if (after > maxRows && after > existing.Count && !planPermit.Allows(child.Id))
                plan.Errors[$"details.{child.Key}"] = [messages.Get(locale.Current, MessageText.TooManyDetailRows, maxRows)];
            ComputeRollups(parent, set, userIds, plan.RollupValues);
            // 彙總的位數來源看表頭這次存檔後的值
            foreach (var rollup in parent.Blocks.SelectMany(b => b.Fields).Where(f =>
                         f is { Type: FieldType.Rollup, Status: FieldStatus.Active, Config.ScaleFrom: not null }
                         && f.Config.Rollup?.SourceFieldId == set.ParentField.Id))
                if (headerValues is not null && plan.RollupValues.GetValueOrDefault(rollup.Key) is { } total
                    && await scales.ResolveAsync(rollup, await SavedHeaderAsync(), null, ct) is { } limit)
                    plan.RollupValues[rollup.Key] = ScaleFromResolver.Round(total, limit.Scale);
            plan.Sets.Add(set);
        }
        return plan;
    }

    /// <summary>值的原文（比較表頭欄位這次有沒有改）；沒有值與 null 視同相同。</summary>
    private static string? RawOf(JsonElement? v) => v is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } e ? e.GetRawText() : null;

    /// <summary>以 parent 為表頭、可查閱（Active 或 Closed）的明細模組（含區塊、欄位、規則），依 Key 排序。</summary>
    internal static async Task<List<Module>> ReadableDetailModulesAsync(IModuleRepository modules, Module parent, CancellationToken ct)
    {
        var result = new List<Module>();
        foreach (var (listed, _) in await modules.ListDetailModulesAsync(parent.Key, ct))
            if (listed.IsReadable())
                result.Add((await modules.GetByIdAsync(listed.Id, includeChildren: true, ct))!);
        return result.OrderBy(m => m.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>parent 是明細模組時，它的表頭是否也是明細（parent 已是子表）。</summary>
    private async Task<bool> ParentOfDetailIsDetailAsync(Module parent, CancellationToken ct) =>
        ModuleRelations.ParentKeyOf(parent) is { } key && await modules.GetByKeyAsync(key, includeChildren: true, ct) is { } p && ModuleRelations.IsDetail(p);

    /// <returns>非 null 表示整個請求要直接回的結果：列的 rowVersion 不符（409）、子表的授權失敗。</returns>
    private async Task<ServiceResult?> PrepareRowAsync(
        DetailSet set, DetailRowInput row, string prefix, Record? parentRecord, IReadOnlySet<string> userIds,
        Dictionary<string, string[]> errors, CancellationToken ct, IReadOnlyDictionary<string, JsonElement?>? parentValues = null,
        bool keepComputedRows = false, HeaderState? header = null, bool mirrors = false,
        IReadOnlyDictionary<string, JsonElement?>? chainHeader = null, IReadOnlySet<long>? changedParentRefs = null,
        IReadOnlyDictionary<string, JsonElement?>? scaleHeader = null, PermissionAction action = PermissionAction.Edit,
        Func<Task<IReadOnlyDictionary<string, JsonElement?>>>? headerOf = null, FormulaParent? formulaParent = null)
    {
        Record? record = null;
        Dictionary<string, JsonElement?>? previous = null;
        if (row.Id is { } id)
        {
            record = set.Existing.FirstOrDefault(r => r.Id == id);
            if (record is null || set.Changes.Any(c => c.Record == record))
            {
                errors[prefix + RecordValueProcessor.RecordErrorKey] = [messages.Get(locale.Current, MessageText.DetailRowNotFound)];
                return null;
            }
            if (record.RowVersion != row.RowVersion) return ServiceResult.Stale();
            previous = RecordValueProcessor.Parse(record.ValuesJson);
            if (row.Delete)
            {
                // 明細列自己的全單唯讀只鎖這一列，刪除也擋
                if (RuleEngine.Evaluate(set.Child, previous, previous, registry, userIds, time.Today).ReadOnlyAll)
                    errors[prefix + RecordValueProcessor.RecordErrorKey] = [messages.Get(locale.Current, MessageText.RecordReadOnly)];
                else set.Changes.Add(new DetailRowChange(record, previous, null));
                return null;
            }
        }
        else if (row.Delete) return null; // 還沒存過的列又被刪掉：不做任何事

        // 表頭欄位一律由伺服器填入，請求帶的值忽略
        var parentKey = set.ParentField.Key;
        var input = (row.Values ?? []).Where(kv => kv.Key != parentKey).ToDictionary(kv => kv.Key, kv => kv.Value);
        var hidden = CopiedHidden.Of(set.Child, set.Permissions, mirrors ? row.SystemKeys : null);
        var reader = record is null ? set.Reader : audience.Of(set.Child, record, set.Permissions);
        // 可手選明細追溯（s2e §4.3）：明細列上的推得、鎖與凍結；錯誤掛在該列（明細列的凍結也以列錯誤回報）
        var picked = await linePick.ApplyAsync(set.Child, record?.Id, input, previous, row.SystemKeys, mirrors,
            RecordValueProcessor.WritablePredicate(set.Child, previous, set.Permissions, registry, userIds, time.Today), reader, ct,
            headerOf ?? (parentRecord is null ? null : () => Task.FromResult<IReadOnlyDictionary<string, JsonElement?>>(RecordValueProcessor.Parse(parentRecord.ValuesJson))), set.Permissions.CanSee);
        if (picked.Denied) return picked.Result;   // 看不到挑選條件：整個請求 403（vg1 設計 §7.3）
        if (picked.Error is { } pickError)
        {
            errors[prefix + picked.ErrorKey] = [pickError.Resolve(messages, locale.Current)];
            return null;
        }
        var refHidden = new HashSet<long>(hidden.FieldIds);
        refHidden.UnionWith(picked.DerivedReferenceIds);
        var validRefKeys = new Dictionary<long, IReadOnlySet<string>>(
            await refs.ValidKeysAsync(set.Child, input, previous, ct, refHidden));
        if (previous is null)
        {
            // 新增表頭時還沒有 Id：先用 0 通過必填與參照檢查，寫入時換成表頭的 Id
            var parentId = parentRecord?.Id ?? 0;
            input[parentKey] = JsonSerializer.SerializeToElement(parentId);
            validRefKeys[set.ParentField.Id] = new HashSet<string> { parentId.ToString() };
        }
        RecordValueProcessor.RejectFrozenInput(set.Child, input, previous, userIds, registry, set.Permissions, validRefKeys, row.SystemKeys, locale.SystemDefault);
        // 履約欄位的人工輸入看的是丟掉之前的值（唯讀欄位也能手填）
        var typed = new Dictionary<string, JsonElement?>(input);
        var dropped = RecordValueProcessor.DropUnwritable(set.Child, input, set.Permissions,
            RecordValueProcessor.WritablePredicate(set.Child, previous, set.Permissions, registry, userIds, time.Today),
            new HashSet<string>([parentKey, .. row.SystemKeys ?? new HashSet<string>(), .. picked.SystemKeys]));
        validRefKeys = RecordValueProcessor.Without(validRefKeys, dropped);
        var manualKeys = RecordValueProcessor.ManualKeysOf(set.Child, input,
            RecordValueProcessor.WritablePredicate(set.Child, previous, set.Permissions, registry, userIds, time.Today), row.ManualKeys);
        var systemKeys = new HashSet<string>(await fill.ApplyAsync(set.Child, input, previous, validRefKeys,
            RecordValueProcessor.WritablePredicate(set.Child, previous, set.Permissions, registry, userIds, time.Today), ct, manualKeys, parentValues: chainHeader));
        var refFilled = systemKeys.ToHashSet();
        var chainDefaults = new Dictionary<string, JsonElement?>();
        systemKeys.UnionWith(await chainFill.ApplyAsync(set.Child, input, previous, validRefKeys, chainHeader, changedParentRefs ?? new HashSet<long>(),
            RecordValueProcessor.WritablePredicate(set.Child, previous, set.Permissions, registry, userIds, time.Today), reader, ct, chainDefaults, manualKeys,
            new HashSet<string>([.. row.SystemKeys ?? new HashSet<string>(), .. picked.SystemKeys, .. refFilled])));
        systemKeys.UnionWith(picked.SystemKeys);
        if (row.SystemKeys is not null) systemKeys.UnionWith(row.SystemKeys);
        systemKeys.UnionWith(await lookupFill.ApplyAsync(set.Child, input, previous, chainHeader, record?.Id,
            new HashSet<string>([.. row.SystemKeys ?? new HashSet<string>(), .. picked.SystemKeys]),
            RecordValueProcessor.WritablePredicate(set.Child, previous, set.Permissions, registry, userIds, time.Today), ct, manualKeys));
        systemKeys.UnionWith(await perUnit.ApplyAsync(set.Child, input, previous, chainHeader, record?.Id, refFilled, chainDefaults,
            RecordValueProcessor.WritablePredicate(set.Child, previous, set.Permissions, registry, userIds, time.Today), ct,
            new HashSet<string>([.. row.SystemKeys ?? new HashSet<string>(), .. picked.SystemKeys]), manualKeys));
        var merged = previous is null ? new Dictionary<string, JsonElement?>() : new Dictionary<string, JsonElement?>(previous);
        foreach (var (key, value) in input) merged[key] = value;
        var scaleOverrides = await scales.FormulaOverridesAsync(set.Child, merged, scaleHeader, ct);
        var formulaEnv = (await envs.ForAsync(set.Child, ct)) with { Parent = formulaParent };
        Dictionary<string, JsonElement?> CopyOfInput()
        {
            var copy = new Dictionary<string, JsonElement?>(input);
            References.ChainLookupMisses.Carry(input, copy);   // 預設鏈查不到的說明跟著輸入走到必填檢查
            return copy;
        }
        (Dictionary<string, JsonElement?> Values, Dictionary<string, string[]> Errors) ProcessRow(IReadOnlyDictionary<string, JsonElement?>? rollups) =>
            RecordValueProcessor.Process(
                set.Child, CopyOfInput(), previous, userIds, registry, hidden.Permissions,
                new RuleContext(time.Today, locale.Current, messages, locale.SystemDefault, formulaEnv), validRefKeys,
                rollupValues: rollups, parentValues: parentValues, systemKeys: systemKeys,
                keepComputed: keepComputedRows && previous is not null
                    ? set.Child.Blocks.SelectMany(b => b.Fields).Where(f => f.Type is FieldType.Formula or FieldType.Rollup).Select(f => f.Id).ToHashSet()
                    : null,
                scaleOverrides: scaleOverrides, patternExempt: mirrors ? row.SystemKeys : null, requiredAnyway: picked.SkippedKeys);
        var (values, rowErrors) = ProcessRow(null);
        // 子表（s2g5 審查 R10）：先準備子表取得最終彙總，有彙總就帶著它重跑明細的公式、規則與驗證（同表頭處理明細彙總的順序）
        var (subFailure, sub) = await PrepareSubAsync(set, row, record, previous, values, prefix, userIds, errors, action, keepComputedRows, reader, ct, mirrors, headerOf);
        if (subFailure is not null) return subFailure;
        if (sub is { RollupValues.Count: > 0 }) (values, rowErrors) = ProcessRow(sub.RollupValues);
        await LinePickStep.CheckDerivedUnchangedAsync(set.Child, previous, values, row.SystemKeys, mirrors, reader,
            e => e.Resolve(messages, locale.Current), rowErrors, ct);
        await refs.AddParentErrorsAsync(set.Child, values, previous, reader, header, rowErrors, ct,
            mirrors ? row.SystemKeys : null);
        await lookupCandidates.AddErrorsAsync(set.Child, values, previous, reader, chainHeader, record?.Id, null,
            mirrors ? row.SystemKeys : null, rowErrors, ct);
        await scaleCheck.AddErrorsAsync(set.Child, values, previous, reader, scaleHeader, mirrors ? row.SystemKeys : null, rowErrors, ct, changedParentRefs);
        CopiedHidden.MaskErrors(rowErrors, hidden.FieldIds, messages.Get(locale.Current, MessageText.RefParentMismatchHidden));
        foreach (var (key, messages) in rowErrors) errors[prefix + key] = messages;
        var change = new DetailRowChange(record, previous, values)
        {
            TraceInputs = TraceInputsOf(set.Child, typed, previous, set.Permissions, userIds), SystemKeys = row.SystemKeys,
            Sub = sub
        };
        set.Changes.Add(change);
        return null;
    }

    /// <summary>
    /// 子表（s2g5 C-05）：明細列下的子表列和表頭存檔同一個交易。授權由 guard 往上找到最上層表頭（動作與資料範圍沿用表頭），
    /// 明細列全單唯讀時它的子表列一起唯讀；子表彙總到明細列的彙總欄位。
    /// </summary>
    private async Task<(ServiceResult? Failure, DetailPlan? Sub)> PrepareSubAsync(
        DetailSet set, DetailRowInput row, Record? record, IReadOnlyDictionary<string, JsonElement?>? previous,
        Dictionary<string, JsonElement?> values, string prefix, IReadOnlySet<string> userIds, Dictionary<string, string[]> errors,
        PermissionAction action, bool keepComputedRows, ErrorReader reader, CancellationToken ct, bool mirrors = false,
        Func<Task<IReadOnlyDictionary<string, JsonElement?>>>? headerOf = null)
    {
        var subRows = row.Details?.Where(kv => kv.Value is { Count: > 0 }).ToDictionary(kv => kv.Key, kv => kv.Value);
        var subModules = await ReadableDetailModulesAsync(modules, set.Child, ct);
        if (subModules.Count == 0)
        {
            foreach (var key in subRows?.Keys ?? Enumerable.Empty<string>())
                errors[$"{prefix}details.{key}"] = [messages.Get(locale.Current, MessageText.UnknownDetail)];
            return (null, null);
        }
        var readOnlyLine = previous is not null && RuleEngine.Evaluate(set.Child, previous, previous, registry, userIds, time.Today).ReadOnlyAll;
        // 存檔時自動分配（§10.4）：沖銷照原分錄鏡像、全單唯讀的明細列不填
        if (!mirrors && !readOnlyLine)
            subRows = await autoFill.AddAsync(set.Child, subModules.Where(c => c.IsWritable()).ToList(), record, values, subRows, headerOf, ct);
        if (subRows is { Count: > 0 } && readOnlyLine)
        {
            errors[prefix + RecordValueProcessor.RecordErrorKey] = [messages.Get(locale.Current, MessageText.RecordReadOnly)];
            return (null, null);
        }
        // 審查 R4：沿用這次表頭操作的動作（編輯既有表頭時新增明細列仍是 Edit），不因明細列是新的就改驗根表頭 Add
        var sub = await PrepareAsync(set.Child, record, action, subRows, set.Permissions, ct,
            () => Task.FromResult<IReadOnlyDictionary<string, JsonElement?>>(values), keepComputedRows, reader: reader);
        if (sub.Failure is { } failure) return (failure, null);
        foreach (var (key, messages) in sub.Errors) errors[prefix + key] = messages;
        return (null, sub);
    }

    /// <summary>
    /// 履約欄位的人工輸入（s2e §4.4「人工輸入的寫入路徑」第 1、2 點）：只豁免 Config.ReadOnly——權限不可寫、規則唯讀、生命週期鎖照舊忽略；
    /// 送來的值和保存值相等（同位數比較，沒有值當 0）或沒送都不算輸入。值本身照唯讀保留舊值，由履約階段決定基準量。
    /// </summary>
    private Dictionary<long, decimal>? TraceInputsOf(
        Module child, IReadOnlyDictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        EffectivePermissions perms, IReadOnlySet<string> userIds)
    {
        Dictionary<long, decimal>? result = null;
        RuleOutcome? rules = null;
        foreach (var f in child.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active && f.Config.TraceTotal is not null))
        {
            if (!input.TryGetValue(f.Key, out var raw) || !perms.CanWrite(f) || perms.Frozen.ContainsKey(f.Id)) continue;
            if (previous is not null && (rules ??= RuleEngine.Evaluate(child, previous, previous, registry, userIds, time.Today)).ReadOnlyFieldIds.Contains(f.Id)) continue;
            decimal value;
            if (raw is null || raw.Value.ValueKind == JsonValueKind.Null) value = 0;
            else if (raw.Value.ValueKind == JsonValueKind.Number) value = raw.Value.GetDecimal();
            else if (raw.Value.ValueKind == JsonValueKind.String && decimal.TryParse(raw.Value.GetString(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var parsed)) value = parsed;
            else continue;
            var saved = previous is null ? 0 : ConversionService.ConversionLedger.NumberOf(previous, f.Key) ?? 0;
            if (value == saved) continue;
            (result ??= [])[f.Id] = value;
        }
        return result;
    }

    /// <summary>資料庫裡沒被這次請求修改或刪除的列，加上這次新增與修改後的列（決策 4 第 4 步）。</summary>
    private void ComputeRollups(Module parent, DetailSet set, IReadOnlySet<string> userIds, Dictionary<string, JsonElement?> into)
    {
        var rollups = parent.Blocks.SelectMany(b => b.Fields)
            .Where(f => f is { Type: FieldType.Rollup, Status: FieldStatus.Active } && f.Config.Rollup?.SourceFieldId == set.ParentField.Id)
            .ToList();
        if (rollups.Count == 0) return;
        var touched = set.Changes.Where(c => c.Before is not null).Select(c => c.Record!.Id).ToHashSet();
        var rows = set.Existing.Where(r => !touched.Contains(r.Id))
            .Select(r => (IReadOnlyDictionary<string, JsonElement?>)RecordValueProcessor.Parse(r.ValuesJson))
            .Concat(set.Changes.Where(c => c.After is not null).Select(c => (IReadOnlyDictionary<string, JsonElement?>)c.After!))
            .ToList();
        foreach (var rollup in rollups)
            into[rollup.Key] = RollupCalculator.Compute(rollup, set.Child, rows, time.Today, userIds, registry);
    }

    /// <summary>寫入明細列（決策 4 第 8 步）；parentRecord 必須已有 Id。呼叫端負責 CommitAsync。</summary>
    public async Task ApplyAsync(DetailPlan plan, Record parentRecord, CancellationToken ct)
    {
        var now = time.Now;
        foreach (var set in plan.Sets)
            foreach (var change in set.Changes)
            {
                if (change.After is not { } values)
                {
                    // 明細模組不能被參照，刪除列不需要第 5 階段的刪除規劃
                    change.Record!.DeleteFlag = true;
                    Touch(change.Record, now);
                    history.Deleted(change.Record);
                    await DeleteSubRowsAsync(set.Child, change.Record, now, ct);
                    continue;
                }
                values[set.ParentField.Key] = JsonSerializer.SerializeToElement(parentRecord.Id);
                var record = change.Record;
                if (record is null)
                {
                    await RecordAutoNumbers.AssignAsync(sequences, set.Child, values, now, parentRecord.Id, ct);
                    record = new Record
                    {
                        ModuleId = set.Child.Id,
                        OwnerUserId = parentRecord.OwnerUserId,
                        RowVersion = Guid.NewGuid().ToString()
                    };
                    record.StampCreated(user.UserId, now);
                }
                else Touch(record, now);
                FieldLocks.Restore(set.Child, set.Permissions.Frozen, change.Before, values);   // 生命週期鎖第二道
                record.Title = RecordValueProcessor.TitleOf(set.Child, values, locale.SystemDefault);
                record.ValuesJson = RecordValueProcessor.Serialize(values);
                await records.ReplaceIndexAsync(record, RecordIndexer.Build(set.Child, values, registry), ct);
                if (change.Record is null)
                {
                    records.Add(record);
                    history.Created(record);
                    change.Record = record;
                }
                else history.Updated(record, set.Child, change.Before, values);
                foreach (var (fieldId, input) in change.TraceInputs ?? [])
                    traceInputs.Add(record, fieldId, input, set.Permissions.CanSee, change.SystemKeys?.Contains($"f_{fieldId}") == true);
            }
        // 子表（s2g5 C-05）：明細列先存檔取得 Id，子表列才能指向它；失敗時 TransactionBehavior 一起回滾
        var withSub = plan.Sets.SelectMany(s => s.Changes).Where(c => c.Sub is { } sub && sub.Sets.Any(x => x.Changes.Count > 0) && c.Record is not null).ToList();
        if (withSub.Count == 0) return;
        await uow.CommitAsync(ct);
        foreach (var change in withSub) await ApplyAsync(change.Sub!, change.Record!, ct);
    }

    /// <summary>刪掉明細列時它的子表列一起刪（子表不能被參照，同明細列刪除）。</summary>
    private async Task DeleteSubRowsAsync(Module child, Record line, DateTime now, CancellationToken ct)
    {
        foreach (var (sub, parentField) in await modules.ListDetailModulesAsync(child.Key, ct))
            foreach (var row in (await records.ListByRefAsync(parentField.Id, line.Id.ToString(), ct)).Where(r => !r.DeleteFlag && r.ModuleId == sub.Id))
            {
                row.DeleteFlag = true;
                Touch(row, now);
                history.Deleted(row);
            }
    }

    private static string? RefKey(JsonElement? v) =>
        v is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } e ? Domain.FieldTypes.Handlers.ReferenceHandler.KeyOf(e) : null;

    private void Touch(Record r, DateTime now)
    {
        r.RowVersion = Guid.NewGuid().ToString();
        r.StampModified(user.UserId, now);
    }
}
