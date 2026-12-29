using DynamicModules.Domain.Authorization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.SchemaService.Data;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.SchemaService.Queries.GetModuleSchema;

/// <summary>
/// 組執行期 schema，執行期（GetModuleSchemaHandler）與設計器預覽（GetPreviewSchemaHandler）共用；
/// 權限由呼叫端傳入，這裡不做授權；例外是子表分配的建議（指向另一個模組），只在呼叫端自己能用建議 API 時才帶。
/// </summary>
public class ModuleSchemaBuilder(
    IModuleRepository modules, FieldTypeRegistry registry, ReferenceProviderRegistry providers, ILedgerRepository ledgers,
    IConversionRepository conversions, IEventRepository events, ICheckRepository checks, IDynamicAccessGuard guard, IAppRepository apps,
    PeriodLockService.PeriodLockIndex periodLockIndex, StructureService.StructureCatalog structures, PlanService.PlanCatalog plans)
{
    /// <param name="detailPermissions">明細模組對目前呼叫端的權限；null 表示略過該明細。</param>
    /// <param name="permittedTransitions">使用者能做的狀態轉移；null 表示全部（設計器預覽）。</param>
    /// <param name="guardedPickers">
    /// 有守衛的參照欄位要不要帶 PickUrl。呼叫端查不了來源欄位時不帶：設計器預覽的模組可能還沒啟用，簽核臨時讀取沒有一般讀取權。
    /// </param>
    public async Task<ModuleSchemaResponse> BuildAsync(
        Module module, EffectivePermissions p, Func<Module, Task<EffectivePermissions?>> detailPermissions, CancellationToken ct,
        IReadOnlyCollection<WorkflowTransition>? permittedTransitions = null, bool guardedPickers = true)
    {
        var (titleKey, blocks) = await BuildAsync(module, p, excludeFieldId: null, guardedPickers, ct);
        var rules = await ToSchemaRulesAsync(module, blocks, ct);

        var (details, etagVersion, permHash) = await DetailsAsync(
            module, p, detailPermissions, guardedPickers, ct, blocks.SelectMany(b => b.Fields).ToList());
        var workflow = WorkflowOf(module, blocks, permittedTransitions);
        if (workflow is not null)
            permHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                permHash + "|" + string.Join(",", workflow.Transitions.Select(t => $"{t.From}>{t.To}{(t.Approval ? "!" : "")}"))))) [..8].ToLowerInvariant();

        // 容許比例的退回值（s2f §8.3）取自轉換定義：併進版本字串，改轉換比例後快取的 schema 不會被 304 沿用
        // 子表的分配描述取自事件、檢查與分錄定義（改它們不會升模組版本）：併進版本字串，避免 304 沿用舊描述
        etagVersion += AllocationTag(details);

        var (withFallbacks, withFallbackDetails, fallbackTag) = await ToleranceFallbacksAsync(module, blocks, details, ct);
        blocks = withFallbacks;
        details = withFallbackDetails;
        etagVersion += fallbackTag;

        // 帶 PickUrl 的 schema 換版本字串：模組版本沒變，升級前快取的舊 schema 才不會被 304 沿用
        if (blocks.SelectMany(b => b.Fields).Concat(details?.SelectMany(d => d.Fields) ?? []).Any(f => f.Reference?.PickUrl is not null))
            etagVersion += ".pick";

        // 外部資料來源的目標（txh）：宣告在應用程式上、升級時才變，模組版本不一定跟著升，併進版本字串避免 304 沿用
        // 只解析擁有這個模組的應用程式的宣告（來源只寫自己套件的模組）
        var feedTarget = (await apps.ListAsync(ct)).Where(a => !string.IsNullOrWhiteSpace(a.FeedsJson) && a.Modules.Any(m => m.ModuleId == module.Id))
            .SelectMany(a => DataFeedService.FeedDeclarations.Parse(a.FeedsJson).Select(f => new DataFeedService.DeclaredFeed(a, f)))
            .Any(f => f.TargetModuleId == module.Id);
        if (feedTarget) etagVersion += ".feed";
        // 期間鎖定（s3b 設計 §11）：已鎖定的組、依據欄位看得到才帶；鎖定日變了 ETag 跟著變
        var visible = blocks.SelectMany(b => b.Fields).Select(f => f.Id).ToHashSet();
        var periodLocks = new List<PeriodLockService.PeriodLockSchemaDto>();
        foreach (var (group, member) in await periodLockIndex.MembershipsAsync(module.Id, ct))
            if (group.LockedThrough is { } through && PeriodLockService.PeriodLockIndex.FieldOf(module, member.DateFieldId) is { } dateField
                && visible.Contains(dateField.Id))
                periodLocks.Add(new PeriodLockService.PeriodLockSchemaDto(group.Code, group.NameI18n, dateField.Key, through));
        if (periodLocks.Count > 0)
            etagVersion += ".pl" + string.Join("-", periodLocks.Select(l => $"{l.Code}{l.LockedThrough:yyyyMMdd}"));

        // 結構（s4p2 K-02）：以這個模組為表頭、讀者看得到表頭上結構欄位的才列（明細側欄位由展開 API 再檢查）
        var structureCodes = (await structures.OfHeaderAsync(module.Id, ct))
            .Where(st => new[] { st.Output, st.Base, st.Date, st.Status }.All(f => visible.Contains(f.Id))).Select(st => st.Code).ToList();
        if (structureCodes.Count > 0) etagVersion += ".st" + string.Join("-", structureCodes);

        // 計畫的執行紀錄（s4p4 K-06）：宣告在應用程式上，升版改按鈕文字或說明不會升模組版本，內容併進版本字串
        var plan = module.PlanKey is { } planKey && !ModuleRelations.IsDetail(module) ? await plans.RunInfoAsync(planKey, ct) : null;
        if (plan is not null)
            etagVersion += ".run" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan)))[..8].ToLowerInvariant();

        var closed = module.Status == ModuleStatus.Closed;
        var ledger = await ledgers.IsLedgerModuleAsync(module.Id, ct);
        var allocation = ledger && (await ledgers.GetByModuleAsync(module.Id, ct))?.Definition.Allocation is not null;
        return new ModuleSchemaResponse(
            module.Key, module.ProgramCode, module.NameI18n, module.Icon, titleKey, module.Version, blocks,
            new SchemaPermissions(p.Can(PermissionAction.Read), !closed && p.Can(PermissionAction.Add), !closed && !ledger && p.Can(PermissionAction.Edit),
                !closed && !ledger && module.PlanKey is null && p.Can(PermissionAction.Delete), p.Can(PermissionAction.PrintExport), p.Can(PermissionAction.Pricing)), rules, module.Kind, module.HostEntityKey,
            details, workflow, closed, ledger, module.TitleTemplate is not null, module.TasksEnabled,
            module.Workflow?.Transitions.Any(t => t.Approval is { Required: true }) == true)
        {
            PermHash = permHash, ETagVersion = etagVersion + (module.Copy is { Enabled: true } ? ".cp" : ""), Allocation = allocation, FeedTarget = feedTarget,
            CanCopy = module.Copy is { Enabled: true } && !closed && p.Can(PermissionAction.Read) && p.Can(PermissionAction.Add),
            Structures = structureCodes.Count > 0 ? structureCodes : null,
            Plan = plan,
            PeriodLocks = periodLocks.Count > 0 ? periodLocks : null,
        };
    }

    /// <summary>狀態欄位對我隱藏時不外露狀態機。</summary>
    private static SchemaWorkflow? WorkflowOf(
        Module module, List<SchemaBlock> visibleBlocks, IReadOnlyCollection<WorkflowTransition>? permitted)
    {
        if (module.Workflow is not { } wf || !visibleBlocks.SelectMany(b => b.Fields).Any(f => f.Id == wf.StatusFieldId)) return null;
        var allowed = permitted ?? wf.Transitions.Where(t => t.Auto is null).ToList();   // 自動轉移不能手動執行（s2e §4.9）
        return new SchemaWorkflow(wf.StatusFieldKey, $"opt_{wf.InitialOptionId}",
            wf.States.Select(s => new SchemaWorkflowState($"opt_{s.OptionId}", s.ReadOnly, s.Amending is not null, s.Amending?.ReasonRequired == true, s.Cancelled)).ToList(),
            allowed.Select(t => new SchemaWorkflowTransition($"opt_{t.From}", $"opt_{t.To}", t.Approval is { Required: true })).ToList());
    }

    /// <summary>表頭與明細共用：我看得到的標題欄位 key 與區塊／欄位（excludeFieldId 是明細的表頭欄位）。</summary>
    private async Task<(string? TitleKey, List<SchemaBlock> Blocks)> BuildAsync(
        Module module, EffectivePermissions p, long? excludeFieldId, bool guardedPickers, CancellationToken ct,
        (Module Module, EffectivePermissions Permissions)? header = null)
    {
        // 標題欄位（或標題樣板用到的欄位）對我隱藏時不外露它的 key
        var titleField = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == module.TitleFieldId);
        var titleKey = titleField is not null && module.TitleVisibleTo(p) ? titleField.Key : null;
        var references = await ReferencesOfAsync(module, p, guardedPickers, header, ct);
        var blocks = module.Blocks
            .OrderBy(b => b.Sequence).ThenBy(b => b.Id)
            .Select(b => new SchemaBlock(b.Id, b.LabelI18n, b.Collapsed, b.Columns,
                b.Fields.Where(f => f.Status == FieldStatus.Active && f.Id != excludeFieldId && p.CanShow(f))
                    .OrderBy(f => f.Sequence).ThenBy(f => f.Id)
                    .Select(f => ToSchemaField(f, p, references.GetValueOrDefault(f.Id))).ToList()))
            .Where(b => b.Fields.Count > 0)
            // 貢獻者已關閉的區塊（欄位全部凍結）預設收起（共用主檔設計 §7）
            .Select(b => b.Fields.All(f => f.LockedBy is not null) ? b with { Collapsed = true } : b)
            .ToList();
        return (titleKey, blocks);
    }

    /// <summary>
    /// 啟用中的明細模組（依 Key 排序）：權限由 detailPermissions 決定、欄位例外取自明細模組。
    /// 回傳 ETag 用的版本字串與併入明細權限的雜湊。
    /// 子表（s2g5 C-05）：parent 是最上層表頭時，每個明細再帶它的子表；子表權限同樣交給 detailPermissions，
    /// 呼叫端給的都是以最上層表頭解析的權限（D-113：動作與範圍看根表頭、欄位例外看子表模組），子表看不到就不列。
    /// </summary>
    /// <param name="rootFields">最上層表頭對我可見的欄位（子表的依序建議從表頭取維度時用）。</param>
    private async Task<(List<SchemaDetail>? Details, string ETagVersion, string PermHash)> DetailsAsync(
        Module parent, EffectivePermissions parentPermissions,
        Func<Module, Task<EffectivePermissions?>> detailPermissions, bool guardedPickers, CancellationToken ct,
        IReadOnlyList<SchemaField> rootFields, IReadOnlyList<SchemaField>? parentFields = null)
    {
        var versions = new List<string> { parent.Version.ToString() };
        var hashes = new List<string> { parentPermissions.Hash };
        var details = new List<SchemaDetail>();
        var isSubLevel = ModuleRelations.IsDetail(parent);
        foreach (var (listed, parentField) in (await modules.ListDetailModulesAsync(parent.Key, ct)).OrderBy(x => x.Child.Key, StringComparer.Ordinal))
        {
            if (!listed.IsReadable()) continue;
            var child = (await modules.GetByIdAsync(listed.Id, includeChildren: true, ct))!;
            if (await detailPermissions(child) is not { } p) continue;

            var (titleKey, blocks) = await BuildAsync(child, p, parentField.Id, guardedPickers, ct, (parent, parentPermissions));
            var fields = blocks.SelectMany(b => b.Fields).ToList();
            var detail = new SchemaDetail(child.Key, child.NameI18n, parentField.Id, parentField.Key, titleKey,
                fields, await ToSchemaRulesAsync(child, blocks, ct));
            if (isSubLevel)
            {
                // 設計器預覽可以直接看明細模組（沒有上層明細的欄位）：不帶分配描述
                if (parentFields is not null)
                    detail = detail with { Allocation = await SubLineAllocationAsync(parent, parentFields, child, parentField, fields, rootFields, ct) };
            }
            else
            {
                // 明細的子表：表頭本身是明細時不再往下（最多兩層，D-92）
                var (subs, subVersion, subHash) = await DetailsAsync(child, p, detailPermissions, guardedPickers, ct, rootFields, fields);
                if (subs is not null)
                {
                    detail = detail with { Details = subs };
                    versions.Add(subVersion);
                    hashes.Add(subHash);
                }
            }
            details.Add(detail);
            versions.Add(child.Version.ToString());
            hashes.Add(p.Hash);
        }
        if (details.Count == 0) return (null, versions[0], hashes[0]);
        var combined = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", hashes))))[..8].ToLowerInvariant();
        return (details, string.Join(".", versions), combined);
    }

    /// <summary>
    /// 只送啟用中的規則（決策 11）：條件引用我看不到的欄位（或條件解析失敗）整條不送；
    /// 目標拿掉我看不到的欄位與區塊，除 * 外一個不剩就不送。
    /// </summary>
    private async Task<List<SchemaRule>> ToSchemaRulesAsync(Module module, List<SchemaBlock> visibleBlocks, CancellationToken ct)
    {
        var visibleFields = visibleBlocks.SelectMany(b => b.Fields).Select(f => f.Id).ToHashSet();
        var visibleBlockIds = visibleBlocks.Select(b => b.Id).ToHashSet();
        var userIds = await modules.ListUserIdsAsync(ct);
        var result = new List<SchemaRule>();
        foreach (var rule in module.Rules.Where(r => r.Active).OrderBy(r => r.Sequence).ThenBy(r => r.Id))
        {
            if (!RuleReferences.ConditionFieldIdsOf(rule.Condition).All(visibleFields.Contains)) continue;
            if (ConditionParser.Parse(rule.Condition, module, registry, ConditionUsage.Rule, userIds).Error is not null) continue;
            var targets = rule.Targets.Where(t => RuleTarget.TryParse(t, out var target) && target switch
            {
                RecordTarget => true,
                FieldTarget f => visibleFields.Contains(f.FieldId),
                BlockTarget b => visibleBlockIds.Contains(b.BlockId),
                _ => false
            }).ToList();
            if (targets.Count == 0) continue;
            result.Add(new SchemaRule(rule.Kind, rule.Condition, targets,
                rule.OptionIds.Select(id => $"opt_{id}").ToList(), rule.MessageI18n));
        }
        return result;
    }

    /// <summary>我看得到的參照欄位 → 目標名稱與 light 網址；目標已不存在的略過。</summary>
    private async Task<Dictionary<long, SchemaReference>> ReferencesOfAsync(
        Module module, EffectivePermissions p, bool guardedPickers, (Module Module, EffectivePermissions Permissions)? header,
        CancellationToken ct)
    {
        var result = new Dictionary<long, SchemaReference>();
        var fields = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f is { Type: FieldType.Reference, Status: FieldStatus.Active, Config.RefTarget: not null } && p.CanSee(f));
        foreach (var f in fields)
        {
            var target = f.Config.RefTarget!;
            if (target.Kind == ReferenceTarget.ModuleKind)
            {
                var targetModule = await modules.GetByKeyAsync(target.Key, includeChildren: f.Config.ParentFilter is not null, ct);
                if (targetModule is null) continue;
                var lightUrl = $"/modules/{target.Key}/records/light";
                var linePick = guardedPickers && f.Config.LinePick is not null;
                var pickUrl = linePick ? $"/fields/{f.Id}/line-options"
                    : guardedPickers && (f.Config.RefGuard is not null || f.Config.ParentFilter is not null
                        || f.Config.Lookup?.LimitsTargets() == true)
                    ? $"{lightUrl}?sourceModule={Uri.EscapeDataString(module.Key)}&sourceField={Uri.EscapeDataString(f.Key)}" : null;
                var parent = guardedPickers ? ParentOf(f, module, p, header, targetModule) : null;
                SchemaParent? lookupParent = null;
                LookupSelfInfo? lookupSelf = null;
                if (guardedPickers && f.Config.Lookup is { CandidateFieldId: not null } lookup)
                {
                    if (lookup.Match.Any(m => m.EqSpecial is not null)) lookupSelf = await LookupSelfOfAsync(module, lookup, ct);
                    else if (parent is null) lookupParent = LookupParentOf(lookup, module, p, header);
                }
                // s3c K-07：多選與 match 的本單欄位（本模組或表頭）
                LinePickInfo? pick = null;
                if (linePick && (f.Config.LinePick!.Multiple || f.Config.LinePick.Match is { Count: > 0 }))
                {
                    var own = module.Blocks.SelectMany(b => b.Fields).ToList();
                    var headerFields = header?.Module.Blocks.SelectMany(b => b.Fields).ToList() ?? [];
                    var match = (f.Config.LinePick.Match ?? []).Select(m =>
                        own.FirstOrDefault(x => x.Id == m.EqFieldId) is { } o ? new SchemaParent(o.Key, null, o.LabelI18n)
                        : headerFields.FirstOrDefault(x => x.Id == m.EqFieldId) is { } h ? new SchemaParent(h.Key, "header", h.LabelI18n)
                        : new SchemaParent($"f_{m.EqFieldId}", null, new I18nText())).ToList();
                    pick = new LinePickInfo(f.Config.LinePick.Multiple, match);
                }
                result[f.Id] = new SchemaReference(target.Kind, target.Key, targetModule.NameI18n, lightUrl, pickUrl,
                    parent ?? lookupParent, linePick ? true : null, lookupParent is null ? null : true, lookupSelf, pick);
            }
            else if (providers.Get(target.Key) is { } provider)
                result[f.Id] = new SchemaReference(target.Kind, target.Key, provider.Name, $"/entities/{target.Key}/light");
        }
        return result;
    }

    /// <summary>查表候選的上層欄位（第一個引用本模組或表頭的條件）；空白時照樣可以挑（ParentOptional）。</summary>
    private static SchemaParent? LookupParentOf(
        LookupConfig lookup, Module module, EffectivePermissions p, (Module Module, EffectivePermissions Permissions)? header)
    {
        if (lookup.Match.FirstOrDefault(m => m.EqFieldId is not null) is not { } match) return null;
        var holder = match.EqParent ? header?.Module : module;
        var source = holder?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == match.EqFieldId && f.Status == FieldStatus.Active);
        if (source is null || !(match.EqParent ? header!.Value.Permissions : p).CanSee(source)) return null;
        return new SchemaParent(source.Key, match.EqParent ? ParentFilterConfig.HeaderScope : null, source.LabelI18n);
    }

    private async Task<LookupSelfInfo?> LookupSelfOfAsync(Module module, LookupConfig lookup, CancellationToken ct)
    {
        if (await modules.GetByIdAsync(lookup.ModuleId, includeChildren: true, ct) is not { } detail) return null;
        var own = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == lookup.Baseline?.FieldId);
        return new LookupSelfInfo(detail.Key, LookupReader.KeyOfField(lookup.CandidateFieldId!.Value),
            lookup.Baseline is { RefFieldId: null } ? own?.Key : null,
            lookup.ActiveFieldId is { } active ? LookupReader.KeyOfField(active) : null, lookup.Except);
    }

    /// <summary>上層欄位看得到、設定仍有效時才告訴表單監聽哪個欄位；否則挑選清單由伺服器回空（fail closed）。</summary>
    private static SchemaParent? ParentOf(
        Field field, Module module, EffectivePermissions p, (Module Module, EffectivePermissions Permissions)? header, Module target)
    {
        if (ParentFilterRules.Resolve(field.Config, module, header?.Module, target) is not var (source, _)) return null;
        var onHeader = field.Config.ParentFilter!.OnHeader;
        var visible = onHeader ? header!.Value.Permissions.CanSee(source) : p.CanSee(source);
        return visible ? new SchemaParent(source.Key, field.Config.ParentFilter.Scope, source.LabelI18n) : null;
    }

    /// <summary>
    /// 子表的分配描述（s2g5，前端分配抽屜用）：只從既有定義推得，不新增套件鍵。
    /// 1. 明細上 sum、無條件、來源是本子表的彙總欄位，加上被彙總的子表欄位，兩者都要對我可見；否則整個省略。
    /// 2. 應分配量：啟用中的明細檢查「sum(彙總欄位) eq 本列欄位」的那個欄位（對我可見才帶）。
    /// 3. 依序建議：啟用中、each 是本子表的 create 效果，目標分錄宣告了 suggest；餘額每個維度都由 set 的 from 對應——
    ///    前面的維度來自明細列（經子表的上層欄位讀一層）或表頭，最後一個維度來自子表本身的參照欄位，用到的欄位都要對我可見。
    /// 只露出欄位代號與餘額帳代號，不讀任何記錄值；建議本身仍由 suggest API 做授權。
    /// </summary>
    private async Task<SchemaSubLineAllocation?> SubLineAllocationAsync(
        Module line, IReadOnlyList<SchemaField> lineFields, Module sub, Field subParentField, IReadOnlyList<SchemaField> subFields,
        IReadOnlyList<SchemaField> rootFields, CancellationToken ct)
    {
        string? Visible(IReadOnlyList<SchemaField> visible, long id) => visible.FirstOrDefault(f => f.Id == id)?.Key;
        var rollup = line.Blocks.SelectMany(b => b.Fields).Where(f => f is { Type: FieldType.Rollup, Status: FieldStatus.Active }
                && f.Config.Rollup is { Function: RollupFunction.Sum, AggregateFieldId: not null, Condition: null } r && r.SourceFieldId == subParentField.Id)
            .OrderBy(f => f.Id).FirstOrDefault(f => Visible(lineFields, f.Id) is not null && Visible(subFields, f.Config.Rollup!.AggregateFieldId!.Value) is not null);
        if (rollup is null) return null;

        var need = (await checks.ListActiveByModuleAsync(line.Id, ct)).OrderBy(c => c.Id)
            .Select(c => c.Definition)
            .Where(d => d is { Function: "sum", Assert.Op: "eq", Assert.Limit: { Field: not null, Via: null } } && d.FieldId == rollup.Id)
            .Select(d => Visible(lineFields, d.Assert.Limit.Field!.Value)).FirstOrDefault(k => k is not null);
        return new SchemaSubLineAllocation(rollup.Key, Visible(subFields, rollup.Config.Rollup!.AggregateFieldId!.Value)!, need)
        {
            Suggest = await SubLineSuggestAsync(sub, subParentField, lineFields, subFields, rootFields, ct)
        };
    }

    private static string AllocationTag(List<SchemaDetail>? details)
    {
        var all = (details ?? []).SelectMany(d => d.Details ?? []).Where(s => s.Allocation is not null)
            .Select(s => System.Text.Json.JsonSerializer.Serialize(new { s.ModuleKey, s.Allocation, s.Allocation!.Suggest })).ToList();
        return all.Count == 0 ? "" : ".al" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", all))))[..8].ToLowerInvariant();
    }

    /// <summary>
    /// 呼叫端對目標餘額帳要有一般讀取權、範圍全部、維度與數量欄位都看得到，才帶建議設定；不然連帳代號都不出現在 schema。
    /// 根表頭或簽核臨時讀取的授權不能代替目標帳的授權（U1）。這只是建議 API 授權的前半（目標帳）：候選模組的讀取、範圍與排序欄位
    /// 由建議 API 自己再驗（審查 R2），帶了建議設定不代表一定能取得建議，取不到時 API 回 403（最終審查建議 A-C3）。
    /// </summary>
    private async Task<bool> CanSuggestAsync(Module target, LedgerBalance balance, CancellationToken ct)
    {
        if ((await guard.AuthorizeAsync(target, PermissionAction.Read, ct)).Permissions is not { Records.IsAll: true } p) return false;
        var fields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        return balance.Dims.Append(balance.QtyFieldId).All(id => fields.TryGetValue(id, out var f) && p.CanSee(f));
    }

    private async Task<SchemaSubLineSuggest?> SubLineSuggestAsync(
        Module sub, Field subParentField, IReadOnlyList<SchemaField> lineFields, IReadOnlyList<SchemaField> subFields,
        IReadOnlyList<SchemaField> rootFields, CancellationToken ct)
    {
        static string? Visible(IReadOnlyList<SchemaField> visible, long id) => visible.FirstOrDefault(f => f.Id == id)?.Key;
        var effects = (await events.ListAsync(ct)).Where(e => e.Active).SelectMany(e => e.Definition.Effects)
            .Where(fx => fx.Kind == "create" && fx.Each == sub.Key && fx.TargetModuleKey is not null);
        foreach (var fx in effects)
        {
            if (await modules.GetByKeyAsync(fx.TargetModuleKey!, includeChildren: true, ct) is not { } target
                || (await ledgers.GetByModuleAsync(target.Id, ct))?.Definition.Balance is not { Suggest: not null, Dims.Count: > 0 } balance
                || !await CanSuggestAsync(target, balance, ct))
                continue;
            EventFrom? FromOf(long dim) => fx.Set?.FirstOrDefault(s => s.To == dim)?.From is { Row: false, As: null } f ? f : null;
            var dims = new List<SchemaSuggestDim>();
            foreach (var dim in balance.Dims.Take(balance.Dims.Count - 1))
            {
                var key = FromOf(dim) switch
                {
                    { Side: "line", ViaFieldId: var via } f when via == subParentField.Id => Visible(lineFields, f.FieldId) is { } k ? new SchemaSuggestDim("line", k) : null,
                    { Side: "header", ViaFieldId: null } f => Visible(rootFields, f.FieldId) is { } k ? new SchemaSuggestDim("header", k) : null,
                    _ => null
                };
                if (key is null) break;
                dims.Add(key);
            }
            if (dims.Count != balance.Dims.Count - 1) continue;
            if (FromOf(balance.Dims[^1]) is not { Side: "line", ViaFieldId: null } last
                || subFields.FirstOrDefault(f => f.Id == last.FieldId && f.Type == FieldType.Reference) is not { } targetField)
                continue;
            return new SchemaSubLineSuggest(target.Key, dims, targetField.Key);
        }
        return null;
    }

    /// <summary>唯讀欄位複製一份 Config 設 ReadOnly；選項 Active = 啟用且我能選（決策 3）。</summary>
    /// <summary>被 toleranceField 指到的欄位補上 <see cref="SchemaField.ToleranceFallbackPercent"/>；沒有這種欄位時原樣回傳、版本字串不變。</summary>
    private async Task<(List<SchemaBlock> Blocks, List<SchemaDetail>? Details, string Tag)> ToleranceFallbacksAsync(
        Module module, List<SchemaBlock> blocks, List<SchemaDetail>? details, CancellationToken ct)
    {
        var targets = new Dictionary<long, (Module Line, Field Qty)>();
        void Collect(Module m)
        {
            foreach (var qty in m.Blocks.SelectMany(b => b.Fields).Where(f => f.Config.ToleranceFieldId is not null))
                targets[qty.Config.ToleranceFieldId!.Value] = (m, qty);
        }
        Collect(module);
        foreach (var d in details ?? [])
            if (await modules.GetByKeyAsync(d.ModuleKey, includeChildren: true, ct) is { } child) Collect(child);
        // 只算讀者看得到的比例欄位：退回值與版本字串都不能隨看不到的比例改變（vg1 設計 §7.2）
        var shown = blocks.SelectMany(b => b.Fields).Concat((details ?? []).SelectMany(d => d.Fields)).Select(f => f.Id).ToHashSet();
        foreach (var id in targets.Keys.Where(id => !shown.Contains(id)).ToList()) targets.Remove(id);
        if (targets.Count == 0) return (blocks, details, "");

        var all = await conversions.ListAsync(ct);
        var fallbacks = targets.ToDictionary(t => t.Key, t => ConversionService.TolerancePercent.FallbackOf(all, t.Value.Line, t.Value.Qty));
        SchemaField With(SchemaField f) => fallbacks.TryGetValue(f.Id, out var v) ? f with { ToleranceFallbackPercent = v } : f;
        var tag = ".tol" + string.Join("-", fallbacks.OrderBy(kv => kv.Key).Select(kv => kv.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return (blocks.Select(b => b with { Fields = b.Fields.Select(With).ToList() }).ToList(),
            details?.Select(d => d with { Fields = d.Fields.Select(With).ToList() }).ToList(), tag);
    }

    private static SchemaField ToSchemaField(Field f, EffectivePermissions p, SchemaReference? reference) =>
        new(f.Id, f.Key, f.Type, f.LabelI18n,
            // 只顯示組好文字的欄位沒有原值可查：不能篩選與排序
            !p.CanSee(f) ? f.Config with { ReadOnly = true, IsFilterable = false, IsSortable = false }
                : p.CanWrite(f) || f.Config.ReadOnly ? f.Config : f.Config with { ReadOnly = true },
            f.Options.OrderBy(o => o.Sequence).ThenBy(o => o.Id)
                .Select(o => new SchemaOption($"opt_{o.Id}", o.LabelI18n, o.Color,
                    o.Active && !p.UnselectableOptionIds.Contains(o.Id))).ToList(),
            reference,
            p.Frozen.TryGetValue(f.Id, out var owner) ? new SchemaLock(owner.AppKey, owner.AppName) : null);
}
