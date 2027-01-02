using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Security;

/// <summary>
/// 彙總來源的遮罩輸入（給 <see cref="PermissionResolver.Resolve"/>）：
/// <see cref="HiddenSourceFieldIds"/> 是使用者在各彙總來源模組看不到的欄位，依（來源模組、是否經明細參照）分開——
/// 同一來源經明細參照（Pricing 取表頭）與經一般參照（用來源模組自己的權限）看得到的欄位不同，各彙總只看自己路徑那份（#157）；
/// <see cref="RollupPaths"/> 是每個彙總走的路徑；<see cref="ConditionRefs"/>
/// 是每個有加總對象或條件的彙總、以正式 <see cref="ConditionParser"/> 解析出的條件欄位（沒有條件是空集合；來源模組找不到或條件解析失敗是 null＝隱藏）；
/// <see cref="UnreadablePaths"/> 是使用者沒有讀取權的路徑（明細來源看表頭的動作軸），走這些路徑的彙總一律隱藏，含沒有加總對象也沒有條件的筆數彙總（#156）。
/// </summary>
public sealed record RollupSourceMask(
    IReadOnlyDictionary<(long SourceModuleId, bool Detail), IReadOnlySet<long>> HiddenSourceFieldIds,
    IReadOnlyDictionary<long, (long SourceModuleId, bool Detail)> RollupPaths,
    IReadOnlyDictionary<long, IReadOnlySet<long>?> ConditionRefs,
    IReadOnlySet<(long SourceModuleId, bool Detail)> UnreadablePaths)
{
    /// <summary>這個彙總的路徑使用者沒有讀取權（#156）；路徑不明回 false，由 <see cref="HiddenFor"/> 的 null 處理。</summary>
    public bool Unreadable(long rollupFieldId) => RollupPaths.TryGetValue(rollupFieldId, out var path) && UnreadablePaths.Contains(path);

    /// <summary>這個彙總自己路徑的來源隱藏欄位；不知道路徑（來源找不到或停用）回 null＝呼叫端隱藏。</summary>
    public IReadOnlySet<long>? HiddenFor(long rollupFieldId) =>
        RollupPaths.TryGetValue(rollupFieldId, out var path) && HiddenSourceFieldIds.TryGetValue(path, out var hidden) ? hidden : null;
}

/// <summary>
/// 依彙總實際的來源模組算遮罩（mcp1a 第五輪審查必修 7、9）。明細來源：動作軸取表頭、欄位例外取明細；一般參照來源用來源模組自己的權限。
/// 加總對象與彙總條件都看；畫面通道與 MCP 通道相同（#74、#75，使用者 2026-11-21 裁決，取代 mcp1a 計畫 Q3「畫面通道不改」）。
/// </summary>
/// <summary>一批使用者共用的彙總來源資料（來源模組、來源模組的權限輸入、使用者清單），讓逐人算遮罩不再逐人查詢；沒預載到的照舊查詢。</summary>
public sealed class RollupSourceBatch
{
    internal Dictionary<long, Module?> Sources { get; } = [];
    internal Dictionary<string, Module?> Parents { get; } = [];
    internal Dictionary<string, bool> Programs { get; } = [];
    internal Dictionary<(long ModuleId, string UserId), PermissionInputs?> Inputs { get; } = [];
    internal HashSet<string>? UserIds { get; set; }
}

/// <remarks>
/// scoped：同一個 request 內（<see cref="GrantEpoch"/>）記住來源模組（以來源參照欄位為鍵）、來源模組的原始權限輸入（以使用者與來源模組為鍵）與使用者清單，
/// 重複算同一模組不再重查（#83）。來源的定義與 program 一律讀資料庫現在的值、不拿追蹤中的實體（#638）；有 <see cref="RollupSourceBatch"/> 預載的照舊優先用預載。
/// </remarks>
public sealed class RollupSourceMasks(
    IPermissionRepository permissions, IModuleRepository modules, IProgramRepository programs, FieldTypeRegistry registry,
    Dynamic.PlanService.PlanCatalog plans, GrantEpoch epoch)
{
    private (int, int)? _seen;
    private readonly Dictionary<long, Module?> _sources = [];
    private readonly Dictionary<string, Module?> _parents = [];
    private readonly Dictionary<string, bool> _programs = [];
    private readonly Dictionary<string, Dynamic.PlanService.PlanLogFields?> _planLogs = [];
    private readonly Dictionary<(long ModuleId, string UserId), PermissionInputs?> _inputs = [];
    private HashSet<string>? _userIds;

    /// <summary>換了請求就全部重讀（#638）。</summary>
    private void Sync()
    {
        if (!epoch.Moved(ref _seen)) return;
        _sources.Clear();
        _parents.Clear();
        _programs.Clear();
        _planLogs.Clear();
        _inputs.Clear();
        _userIds = null;
    }

    // 全部彙總都要看來源讀取權（#156），含沒有加總對象也沒有條件的筆數彙總
    private static List<Field> NeedingRollups(Module module) => module.Blocks.SelectMany(b => b.Fields)
        .Where(f => f is { Type: FieldType.Rollup, Config.Rollup: not null })
        .ToList();

    /// <summary>為一批使用者預載該模組彙總要用的來源資料（與 <see cref="LoadAsync"/> 的判斷同一組條件）。</summary>
    public async Task<RollupSourceBatch> PrepareAsync(Module module, IReadOnlyCollection<string> userIds, CancellationToken ct)
    {
        Sync();
        var batch = new RollupSourceBatch();
        var loadedInputs = new HashSet<long>();
        foreach (var f in NeedingRollups(module))
        {
            var cfg = f.Config.Rollup!;
            if (!batch.Sources.TryGetValue(cfg.SourceFieldId, out var source))
                batch.Sources[cfg.SourceFieldId] = source = await modules.ReadByFieldIdAsync(cfg.SourceFieldId, ct);
            if (source is null) continue;
            batch.Programs[source.ProgramCode] = await ProgramActiveAsync(source.ProgramCode, null, ct);
            if (loadedInputs.Add(source.Id))
                foreach (var (id, inputs) in await permissions.LoadInputsBatchAsync(userIds, source, ct)) batch.Inputs[(source.Id, id)] = inputs;
            // 來源是明細模組：讀取權看表頭（#156 審查必修 1），表頭的權限輸入一起預載
            if (ModuleRelations.ParentKeyOf(source) is { } parentKey)
            {
                if (!batch.Parents.TryGetValue(parentKey, out var parent))
                    batch.Parents[parentKey] = parent = await modules.ReadByKeyAsync(parentKey, ct);
                if (parent is not null) batch.Programs[parent.ProgramCode] = await ProgramActiveAsync(parent.ProgramCode, null, ct);
                if (parent is not null && loadedInputs.Add(parent.Id))
                    foreach (var (id, inputs) in await permissions.LoadInputsBatchAsync(userIds, parent, ct)) batch.Inputs[(parent.Id, id)] = inputs;
            }
            if (cfg.Condition is not null) batch.UserIds ??= await modules.ListUserIdsAsync(ct);
        }
        return batch;
    }

    /// <summary>
    /// 沒有需要看來源的彙總回 (true, null)；任一來源模組讀不到權限輸入回 (false, null)，呼叫端不放行。
    /// 畫面通道的系統管理員直接回 (true, null)：<see cref="PermissionResolver.Resolve"/> 對他提早回傳，算了也用不到。
    /// </summary>
    /// <param name="approvalGrant">
    /// 這次是為簽核臨時讀取權打開的那一筆記錄算遮罩（#171，權限軸設計 §12.6）：來源模組（與明細來源的表頭）的權限輸入一併換成
    /// 「讀取＋Pricing」，讀取權檢查視為通過；欄位例外、限定可見、「不提供給 AI」、模組與 program 停用照舊。呼叫端要先確認是可動作者。
    /// </param>
    /// <param name="root">
    /// module 是明細模組時傳最上層表頭（s2g5 審查 S5）：明細上彙總子表的欄位，讀取權與 Pricing 看根表頭的動作軸（同 AuthorizeDetailAsync）；
    /// 此時 inputs 是 <see cref="PermissionResolver.DetailInputs"/> 合併後的輸入。null 是一般模組。
    /// </param>
    public async Task<(bool Ok, RollupSourceMask? Mask)> LoadAsync(Module module, PermissionInputs inputs, string userId, CancellationToken ct,
        RollupSourceBatch? batch = null, bool approvalGrant = false, Module? root = null)
    {
        Sync();
        module = inputs.Latest(module);
        var grant = root is null ? module : inputs.Latest(root);
        if (inputs.User.IsSystemAdmin && !inputs.AiMasked) return (true, null);
        var rollups = NeedingRollups(module);
        if (rollups.Count == 0) return (true, null);

        var hidden = new Dictionary<(long, bool), IReadOnlySet<long>>();
        var paths = new Dictionary<long, (long, bool)>();
        var conditionRefs = new Dictionary<long, IReadOnlySet<long>?>();
        var unreadable = new HashSet<(long, bool)>();
        HashSet<string>? userIds = batch?.UserIds;
        foreach (var f in rollups)
        {
            var cfg = f.Config.Rollup!;
            if (batch is null || !batch.Sources.TryGetValue(cfg.SourceFieldId, out var source))
                if (!_sources.TryGetValue(cfg.SourceFieldId, out source))
                    _sources[cfg.SourceFieldId] = source = await modules.ReadByFieldIdAsync(cfg.SourceFieldId, ct);
            var sourceField = source?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(x => x.Id == cfg.SourceFieldId);
            // 來源參照欄位停用：彙總設定已失效（重新啟用前要重驗），同來源找不到，隱藏（含無條件筆數彙總，#156 審查必修 3）
            if (source is null || sourceField is not { Status: FieldStatus.Active })
            {
                conditionRefs[f.Id] = null;
                continue;
            }
            var detail = sourceField.Config.Relation == ReferenceRelation.Detail;

            paths[f.Id] = (source.Id, detail);
            if (!hidden.ContainsKey((source.Id, detail)))
            {
                if (await InputsAsync(source) is not { } sourceInputs) return (false, null);
                // 欄位與金額照路徑算（#157）：經明細參照取表頭（就是這個模組）的 Pricing，經一般參照用來源模組自己的權限
                var resolved = detail
                    ? PermissionResolver.ResolveDetail(grant, source, inputs, sourceInputs)
                    : PermissionResolver.Resolve(source, sourceInputs);
                hidden[(source.Id, detail)] = resolved.HiddenFieldIds;
                // 能不能讀和直接讀來源的 guard 同一套判斷：來源模組要可查閱（Active 或 Closed，同 RecordReadGate 與
                // DetailWriter.ReadableDetailModulesAsync），program 要啟用（同 DynamicAccessGuard），再看 Read。
                // 來源是明細模組就看它表頭的 program 與動作軸，與這次經哪種參照無關；表頭找不到或不可讀就是讀不到（#156 審查必修 1、複審）
                bool readable;
                if (!source.IsReadable()) readable = false;
                else if (detail)
                    readable = await ProgramActiveAsync(grant.ProgramCode, batch, ct) && resolved.Can(PermissionAction.Read);
                else if (ModuleRelations.ParentKeyOf(source) is { } parentKey)
                {
                    if (batch is null || !batch.Parents.TryGetValue(parentKey, out var parent))
                        if (!_parents.TryGetValue(parentKey, out parent))
                            _parents[parentKey] = parent = await modules.ReadByKeyAsync(parentKey, ct);
                    if (!parent.IsReadable() || !await ProgramActiveAsync(parent.ProgramCode, batch, ct)) readable = false;
                    else if (await InputsAsync(parent) is not { } parentInputs) return (false, null);
                    else readable = PermissionResolver.ResolveDetail(parent, source, parentInputs, sourceInputs).Can(PermissionAction.Read);
                }
                else readable = await ProgramActiveAsync(source.ProgramCode, batch, ct) && resolved.Can(PermissionAction.Read);
                if (!readable) unreadable.Add((source.Id, detail));
            }

            // 來源是計畫的執行紀錄：供給、合計、產出單號依讀者遮住，數值或筆數會透露它們，既存的定義一律隱藏（s4p 設計 D-97；設計端由 PlanMaskGuard 拒絕）。
            // 不知道哪些欄位該遮時，有加總對象或條件的都隱藏
            if (source.PlanKey is { } planKey)
            {
                if (!_planLogs.TryGetValue(planKey, out var log)) _planLogs[planKey] = log = await plans.LogFieldsAsync(planKey, ct);
                if (log is null ? cfg.AggregateFieldId is not null || cfg.Condition is not null : ModuleRelations.RollupDependenciesOf(source, f).Any(log.Contains))
                {
                    conditionRefs[f.Id] = null;
                    continue;
                }
            }

            // 加總對象或條件是來源模組的彙總（或引用它的公式）：設計器不允許（FieldRules.CheckRollupAsync），既存定義一律隱藏，
            // 避免經外層彙總推知第二層來源的資料（#156 審查必修 2）
            var sourceFields = source.Blocks.SelectMany(b => b.Fields).ToDictionary(x => x.Id);
            bool OnRollup(long id) => sourceFields.TryGetValue(id, out var x) && ModuleRelations.DependsOnRollup(source, x);
            if (cfg.AggregateFieldId is { } agg && OnRollup(agg))
            {
                conditionRefs[f.Id] = null;
                continue;
            }

            if (cfg.Condition is not { } condition)
            {
                conditionRefs[f.Id] = new HashSet<long>();
                continue;
            }
            // 與 RollupCalculator 同一個 parser：它解析失敗就略過條件、算全部來源列，所以這裡解析失敗（含語意錯誤）一律隱藏
            userIds ??= _userIds ??= await modules.ListUserIdsAsync(ct);
            var parsed = ConditionParser.Parse(condition, source, registry, ConditionUsage.Rule, userIds);
            var refs = parsed.Error is null ? FieldIdsOf(parsed.Node) : null;
            conditionRefs[f.Id] = refs is not null && !refs.Any(OnRollup) ? refs : null;
        }
        return (true, new RollupSourceMask(hidden, paths, conditionRefs, unreadable));

        // 快取存原始值，依呼叫端的通道另外套 AiMasked、依臨時讀取另外提升
        async Task<PermissionInputs?> InputsAsync(Module m)
        {
            if (batch is null || !batch.Inputs.TryGetValue((m.Id, userId), out var raw))
                if (!_inputs.TryGetValue((m.Id, userId), out raw))
                    _inputs[(m.Id, userId)] = raw = await permissions.LoadInputsAsync(userId, m, ct);
            if (raw is null) return null;
            var own = raw with { AiMasked = inputs.AiMasked };
            return approvalGrant ? ApprovalReadGrant.Elevate(own, m) : own;
        }
    }

    /// <summary>program 存在且啟用（同 <see cref="DynamicAccessGuard"/>）；以 program 代碼快取在 request 內，批次有預載就用預載。</summary>
    private async Task<bool> ProgramActiveAsync(string programCode, RollupSourceBatch? batch, CancellationToken ct)
    {
        if (batch is not null && batch.Programs.TryGetValue(programCode, out var preloaded)) return preloaded;
        if (!_programs.TryGetValue(programCode, out var active))
            _programs[programCode] = active = await programs.IsActiveAsync(programCode, ct);
        return active;
    }

    internal static HashSet<long> FieldIdsOf(ConditionNode? node)
    {
        var ids = new HashSet<long>();
        void Walk(ConditionNode? n)
        {
            switch (n)
            {
                case ConditionGroup g:
                    foreach (var c in g.Children) Walk(c);
                    break;
                case FieldCondition c:
                    ids.Add(c.Field.Id);
                    if (c.RefField is { } r) ids.Add(r.Id);
                    break;
            }
        }
        Walk(node);
        return ids;
    }
}
