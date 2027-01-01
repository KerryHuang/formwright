using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>
/// 修改記錄時把送來的值補完：手選推得、參照驗證、帶值鏈、查表與計價。修改的 handler 與匯入的轉移規劃共用（匯入設計 §5.4），
/// 規劃看到的值才會和真的存檔時一樣。不寫入任何東西。
/// </summary>
public sealed class UpdateInputFill(
    LinePickStep linePick, ReferenceValidator refs, ReferenceFill fill, DefaultChainFill chainFill, LookupFill lookupFill, FromUserFill fromUser, PerUnitPrice perUnit,
    ISystemIdentity system, FieldTypeRegistry registry, IBusinessTime time, RequestLocale locale)
{
    /// <summary>補完後的結果；Failure 有值時整個請求以它結束。</summary>
    public sealed record Filled(ServiceResult? Failure, Dictionary<string, JsonElement?> Input,
        IReadOnlyDictionary<long, IReadOnlySet<string>> ValidRefKeys, HashSet<string> SystemKeys, LinePickStep.Outcome Picked)
    {
        public static Filled Fail(ServiceResult failure) => new(failure, [], new Dictionary<long, IReadOnlySet<string>>(), [], null!);
    }

    /// <summary>
    /// 值是人送的（<paramref name="byOperator"/>）時整段暫時離開系統身分：
    /// 挑選條件、參照範圍與帶入的來源值都以送的人判斷，和他自己存檔的結果相同（vg1 設計 §7.3）。
    /// </summary>
    /// <param name="recordId">還沒建立（匯入規劃）時是 null。</param>
    /// <param name="reader">錯誤能帶哪些欄位，看收到它的人（<see cref="ErrorAudience"/>）。</param>
    /// <param name="manualKeys">見 <see cref="UpdateRecordRequest.ManualKeys"/>。</param>
    /// <param name="keptKeys">見 <see cref="UpdateRecordRequest.KeptKeys"/>。</param>
    public async Task<Filled> ApplyAsync(Module module, long? recordId, IReadOnlyDictionary<string, JsonElement?> values,
        IReadOnlyDictionary<string, JsonElement?> previous, EffectivePermissions perms, IReadOnlySet<string> userIds, IReadOnlySet<string>? along, ErrorReader reader, CancellationToken ct,
        IReadOnlySet<string>? requestSystemKeys = null, OperatorInput? byOperator = null, IReadOnlySet<string>? manualKeys = null, IReadOnlySet<string>? keptKeys = null)
    {
        // 沒有開放手選的明細追溯只收系統寫的值：人送來的一律擋，清空與送原值也算，所以排在略過空值、相同值的檢查之前
        if (byOperator is not null && module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active
                && f.Config is { Relation: ReferenceRelation.LineTrace, LinePick: null } && byOperator.Keys.Contains(f.Key)).Select(f => f.Key).ToList() is { Count: > 0 } traces)
            return Filled.Fail(ServiceResult.Invalid(traces.ToDictionary(k => k, _ => new[] { MessageRef.Of(FieldErrors.RefNotFound) })));
        using var asOperator = byOperator is null ? null : system.Suspend();
        // 可手選明細追溯的推得、鎖與凍結（s2e §4.3）排在參照驗證與帶值之前：推得的參照以系統身分驗證，推得的品項仍觸發它自己的帶值
        var input = new Dictionary<string, JsonElement?>(values);
        var writable = RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, time.Today, along);
        var picked = await linePick.ApplyAsync(module, recordId, input, previous, requestSystemKeys, mirror: false, writable, reader, ct,
            canSee: f => perms.CanSee(f) && byOperator?.HiddenFieldIds.Contains(f.Id) != true, operatorKeys: byOperator?.Keys);
        if (picked.Result is { } pickFailed) return Filled.Fail(pickFailed);
        var validRefKeys = await refs.ValidKeysAsync(module, input, previous, ct, picked.DerivedReferenceIds);
        RecordValueProcessor.RejectFrozenInput(module, values, previous, userIds, registry, perms, validRefKeys, requestSystemKeys, locale.SystemDefault);
        HashSet<string> given = [.. requestSystemKeys ?? new HashSet<string>(), .. picked.SystemKeys];
        var dropped = RecordValueProcessor.DropUnwritable(module, input, perms, writable, given);
        validRefKeys = RecordValueProcessor.Without(validRefKeys, dropped);
        // 手填有兩種：這次新送的要寫得進去才算；前一步已經存下的只是保留，不看這一步還能不能寫
        var manual = RecordValueProcessor.ManualKeysOf(module, input, writable, manualKeys).ToHashSet();
        var kept = RestoreKept(input, previous, keptKeys);
        manual.UnionWith(kept);
        bool CanFillIn(Field f) => writable(f) || kept.Contains(f.Key);
        var systemKeys = new HashSet<string>(await fill.ApplyAsync(module, input, previous, validRefKeys, writable, ct, manual));
        var refFilled = systemKeys.ToHashSet();
        var chainDefaults = new Dictionary<string, JsonElement?>();
        systemKeys.UnionWith(await chainFill.ApplyAsync(module, input, previous, validRefKeys, null, new HashSet<long>(), CanFillIn, reader, ct, chainDefaults, manual));
        systemKeys.UnionWith(given);
        // 查表帶值不寫 fromUser 欄位；fromUser 在它之後讀這次實際會保存的依據值，follow 欄位手改回 400（HRM 設計 §7.2、§7.4，審查 r2 P2）
        var noLookup = new HashSet<string>([.. given, .. FromUserFields.TargetKeys(module)]);
        var beforeLookup = FromUserFields.FeedsLookup(module) ? new Dictionary<string, JsonElement?>(input) : null;
        var looked = await lookupFill.ApplyAsync(module, input, previous, null, recordId, noLookup, CanFillIn, ct, manual);
        var fromUserResult = await fromUser.ApplyAsync(module, input, previous, validRefKeys, perms.Frozen, reader, ct);
        if (fromUserResult.Errors.Count > 0) return Filled.Fail(ServiceResult.Invalid(fromUserResult.Errors));
        validRefKeys = fromUserResult.ValidRefKeys;
        systemKeys.UnionWith(fromUserResult.SystemKeys);
        if (beforeLookup is not null && fromUserResult.SystemKeys.Count > 0)
        {
            // 第一次查表的結果連同系統帶值標記一起丟掉，只留補跑實際寫入的（HRM 設計 §7.4 第 17 條，複審 r5 必修 1）
            FromUserFields.ResetForRefill(input, beforeLookup, fromUserResult.SystemKeys);
            looked = await lookupFill.ApplyAsync(module, input, previous, null, recordId, noLookup, CanFillIn, ct, manual);
        }
        systemKeys.UnionWith(looked);
        systemKeys.UnionWith(await perUnit.ApplyAsync(module, input, previous, null, recordId, refFilled, chainDefaults, CanFillIn, ct, given, manual));
        // 只為了讓帶值看得到才補進來的，沒被改就拿掉：這次沒有要改它們
        foreach (var key in kept)
            if (!systemKeys.Contains(key)) input.Remove(key);
        return new Filled(null, input, validRefKeys, systemKeys, picked);
    }

    /// <summary>帶值步驟從這次的輸入判斷有沒有手填：前一步已經存下、這次沒重送的欄位先以保存值補進來。回傳補了哪些鍵。</summary>
    private static HashSet<string> RestoreKept(Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?> previous, IReadOnlySet<string>? keptKeys)
    {
        var kept = (keptKeys ?? new HashSet<string>()).Where(k => !input.ContainsKey(k) && !EventFactLock.Same(previous.GetValueOrDefault(k), null)).ToHashSet();
        foreach (var key in kept) input[key] = previous.GetValueOrDefault(key);
        return kept;
    }
}
