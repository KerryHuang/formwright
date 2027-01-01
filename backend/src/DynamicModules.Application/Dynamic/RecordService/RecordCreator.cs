using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>
/// 新增記錄「明細以外」的步驟（第 7 階段決策 7），POST records 與匯入共用：
/// ValidateAsync 不寫入任何東西；InsertAsync 取號並加進 change tracker，由呼叫端 commit。
/// </summary>
public class RecordCreator(
    IModuleRepository modules, IRecordRepository records, INumberSequenceRepository sequences, FieldTypeRegistry registry,
    ICurrentUser user, ISystemIdentity system, IBusinessTime time, ReferenceValidator refs, ReferenceFill fill, WorkflowEnforcer workflow, RollupRecalc rollups, RecordHistoryWriter history,
    FieldLocks locks, Common.RequestLocale locale, Common.Localization.IMessageCatalog messages, LinePickStep linePick, DefaultChainFill chainFill, FromUserFill fromUser, LookupFill lookupFill, LookupCandidateCheck lookupCandidates, ScaleFromResolver scales, ScaleFromCheck scaleCheck, ErrorAudience audience, PerUnitPrice perUnit, WorkCalendarService.FormulaEnvSource envs)
{
    /// <param name="rollupValues">這次存檔在記憶體算好的彙總值（明細彙總）；沒給的一般參照彙總取空集合的值（第 6 階段 R13）。</param>
    /// <param name="copiedAsIs">照原分錄鏡像過來的欄位鍵（沖銷）：不重驗上層過濾。</param>
    /// <param name="requiredMissing">有給時收集「必填卻沒有值」的欄位鍵。</param>
    /// <returns>Denied 有值時整個請求要直接回它（403，操作者看不到手選來源的條件），不能當成欄位錯誤。</returns>
    public async Task<(Dictionary<string, JsonElement?> Values, Dictionary<string, string[]> Errors, ServiceResult? Denied)> ValidateAsync(
        Module module, EffectivePermissions perms, IReadOnlyDictionary<string, JsonElement?> input,
        IReadOnlyDictionary<string, JsonElement?>? rollupValues, CancellationToken ct, IReadOnlySet<string>? extraSystemKeys = null,
        IReadOnlySet<string>? copiedAsIs = null, ISet<string>? requiredMissing = null, IReadOnlyList<DetailSet>? detailSets = null)
    {
        // 一般參照的彙總：新記錄還沒有子記錄，取空集合的值
        var allRollups = rollupValues is null ? [] : new Dictionary<string, JsonElement?>(rollupValues);
        foreach (var (key, value) in await rollups.EmptyValuesAsync(module, time.Today, ct)) allRollups.TryAdd(key, value);
        var userIds = await modules.ListUserIdsAsync(ct);
        var hidden = CopiedHidden.Of(module, perms, copiedAsIs);
        var reader = audience.Of(module, null, perms);
        // 可手選明細追溯（s2e §4.3）：鏡像沖銷（copiedAsIs）照抄、不重驗不重推
        var filled = new Dictionary<string, JsonElement?>(input);
        var picked = await linePick.ApplyAsync(module, null, filled, null, extraSystemKeys, mirror: copiedAsIs is not null,
            RecordValueProcessor.WritablePredicate(module, null, perms, registry, userIds, time.Today), reader, ct, canSee: perms.CanSee);
        if (picked.Denied) return (filled, [], picked.Result);
        if (picked.Error is { } pickError)
            return (filled, new Dictionary<string, string[]> { [picked.ErrorKey!] = [pickError.Resolve(messages, locale.Current)] }, null);
        var refHidden = new HashSet<long>(hidden.FieldIds);
        refHidden.UnionWith(picked.DerivedReferenceIds);
        var validRefKeys = await refs.ValidKeysAsync(module, filled, null, ct, refHidden);
        RecordValueProcessor.RejectFrozenInput(module, input, null, userIds, registry, perms, validRefKeys, extraSystemKeys, locale.SystemDefault);
        var dropped = RecordValueProcessor.DropUnwritable(module, filled, perms,
            RecordValueProcessor.WritablePredicate(module, null, perms, registry, userIds, time.Today),
            SystemKeysOfRequest(extraSystemKeys, picked.SystemKeys));
        validRefKeys = RecordValueProcessor.Without(validRefKeys, dropped);
        var systemKeys = new HashSet<string>(await fill.ApplyAsync(
            module, filled, null, validRefKeys, RecordValueProcessor.WritablePredicate(module, null, perms, registry, userIds, time.Today), ct));
        var refFilled = systemKeys.ToHashSet();
        var chainDefaults = new Dictionary<string, JsonElement?>();
        systemKeys.UnionWith(await chainFill.ApplyAsync(module, filled, null, validRefKeys, null, new HashSet<long>(),
            RecordValueProcessor.WritablePredicate(module, null, perms, registry, userIds, time.Today), reader, ct, chainDefaults,
            trusted: new HashSet<string>([.. SystemKeysOfRequest(extraSystemKeys, picked.SystemKeys), .. refFilled])));
        systemKeys.UnionWith(picked.SystemKeys);
        if (extraSystemKeys is not null) systemKeys.UnionWith(extraSystemKeys);
        // 查表帶值不寫 fromUser 欄位；fromUser 在它之後，讀這次實際會保存的依據值（HRM 設計 §7.2、§7.4，審查 r2 P2）
        var noLookup = new HashSet<string>([.. SystemKeysOfRequest(extraSystemKeys, picked.SystemKeys), .. FromUserFields.TargetKeys(module)]);
        var writable = RecordValueProcessor.WritablePredicate(module, null, perms, registry, userIds, time.Today);
        var beforeLookup = FromUserFields.FeedsLookup(module) ? new Dictionary<string, JsonElement?>(filled) : null;
        var looked = await lookupFill.ApplyAsync(module, filled, null, null, null, noLookup, writable, ct);
        var fromUserResult = await fromUser.ApplyAsync(module, filled, null, validRefKeys, perms.Frozen, reader, ct);
        if (fromUserResult.Errors.Count > 0) return (filled, fromUserResult.Errors, null);
        validRefKeys = fromUserResult.ValidRefKeys;
        systemKeys.UnionWith(fromUserResult.SystemKeys);
        if (beforeLookup is not null && fromUserResult.SystemKeys.Count > 0)
        {
            // 第一次查表的結果連同系統帶值標記一起丟掉，只留補跑實際寫入的（HRM 設計 §7.4 第 17 條，複審 r5 必修 1）
            FromUserFields.ResetForRefill(filled, beforeLookup, fromUserResult.SystemKeys);
            looked = await lookupFill.ApplyAsync(module, filled, null, null, null, noLookup, writable, ct);
        }
        systemKeys.UnionWith(looked);
        systemKeys.UnionWith(await perUnit.ApplyAsync(module, filled, null, null, null, refFilled, chainDefaults,
            RecordValueProcessor.WritablePredicate(module, null, perms, registry, userIds, time.Today), ct,
            SystemKeysOfRequest(extraSystemKeys, picked.SystemKeys)));
        WorkflowEnforcer.SeedInitial(module, filled, systemKeys);
        var result = RecordValueProcessor.Process(
            module, filled, null, userIds, registry, hidden.Permissions, new RuleContext(time.Today, locale.Current, messages, locale.SystemDefault, await envs.ForAsync(module, ct)), validRefKeys, allRollups, systemKeys: systemKeys, requiredMissing: requiredMissing,
            scaleOverrides: await scales.FormulaOverridesAsync(module, filled, null, ct), patternExempt: copiedAsIs,
            requiredAnyway: picked.SkippedKeys);
        await refs.AddParentErrorsAsync(module, result.values, null, reader, null, result.errors, ct, copiedAsIs);
        await lookupCandidates.AddErrorsAsync(module, result.values, null, reader, null, null, detailSets, copiedAsIs, result.errors, ct);
        await scaleCheck.AddErrorsAsync(module, result.values, null, reader, null, copiedAsIs, result.errors, ct);
        foreach (var (key, messages) in (await workflow.CheckAsync(module, 0, null, result.values, ct)).Errors) result.errors[key] = messages;
        CopiedHidden.MaskErrors(result.errors, hidden.FieldIds, messages.Get(locale.Current, MessageText.RefParentMismatchHidden));
        return (result.values, result.errors, null);
    }

    private static HashSet<string> SystemKeysOfRequest(IReadOnlySet<string>? extra, IEnumerable<string> derived) =>
        [.. extra ?? new HashSet<string>(), .. derived];

    /// <summary>取自動編號、建記錄與索引、寫歷程 Create；擁有者是目前使用者。不 commit。</summary>
    public async Task<Record> InsertAsync(
        Module module, Dictionary<string, JsonElement?> values, string? hostKey, string? hostTitle, CancellationToken ct)
    {
        await RecordAutoNumbers.AssignAsync(sequences, module, values, time.Now, null, ct);
        await locks.RestoreAsync(module, null, values, ct);   // 生命週期鎖第二道：新增時凍結欄位沒有值
        var record = new Record
        {
            ModuleId = module.Id,
            Title = hostTitle ?? RecordValueProcessor.TitleOf(module, values, locale.SystemDefault),
            HostKey = hostKey,
            OwnerUserId = system.OwnerUserId ?? user.UserId,
            ValuesJson = RecordValueProcessor.Serialize(values),
            RowVersion = Guid.NewGuid().ToString()
        };
        record.StampCreated(user.UserId, time.Now);
        await records.ReplaceIndexAsync(record, RecordIndexer.Build(module, values, registry), ct);
        records.Add(record);
        history.Created(record);
        return record;
    }
}
