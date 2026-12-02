using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.WorkflowService;

/// <summary>
/// 狀態機的後端強制（前端只是縮小選項）：新增只能從起始狀態開始；修改時狀態有變就必須有 from → to 的定義，
/// 而且使用者在該轉移的群組內（政策 approval.adminBypassTransitionGroups 開啟時，系統管理員可做任何已定義的轉移；沒有定義的轉移任何人都不行）。
/// </summary>
public class WorkflowEnforcer(
    IPermissionRepository permissions, ICurrentUser user, ISystemIdentity system, RequestLocale locale, TransitionAccess access, IMessageCatalog messages,
    Auto.AutoTransitionGrant autoGrant, IModuleRepository modules)
{
    // 繁中文字取自字串表；既有測試還以字串用這兩句（簽核已改走鍵）
    public static readonly string NotAllowedMessage = MessageText.Get(null, MessageText.WorkflowNotAllowed);
    public static readonly string NotPermittedMessage = MessageText.Get(null, MessageText.WorkflowNotPermitted);

    private static bool HasState(JsonElement? v) =>
        v is { ValueKind: not JsonValueKind.Null } s && !(s.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(s.GetString()));

    /// <summary>新增時沒有帶狀態（沒送、null、空字串）就補上起始狀態（系統填入，不受欄位唯讀影響）。</summary>
    public static void SeedInitial(Module module, Dictionary<string, JsonElement?> input, HashSet<string> systemKeys)
    {
        if (module.Workflow is not { } wf) return;
        if (input.TryGetValue(wf.StatusFieldKey, out var v) && HasState(v)) return;
        Seed(wf, input, systemKeys);
    }

    /// <summary>
    /// 修改時，狀態機是後來才設定的既有記錄（沒有狀態）在這次存檔補上起始狀態，不留沒有狀態的記錄；
    /// 這次請求自己帶了狀態就照請求的處理（之後由 <see cref="CheckAsync"/> 判斷轉移）。
    /// </summary>
    public static void SeedMissingState(
        Module module, IReadOnlyDictionary<string, JsonElement?> previous, Dictionary<string, JsonElement?> input, HashSet<string> systemKeys)
    {
        if (module.Workflow is not { } wf || wf.StateOf(previous) is not null) return;
        if (input.TryGetValue(wf.StatusFieldKey, out var v) && HasState(v)) return;
        Seed(wf, input, systemKeys);
    }

    private static void Seed(Workflow wf, Dictionary<string, JsonElement?> input, HashSet<string> systemKeys)
    {
        input[wf.StatusFieldKey] = JsonSerializer.SerializeToElement($"opt_{wf.InitialOptionId}");
        systemKeys.Add(wf.StatusFieldKey);
    }

    /// <summary>使用者能做的轉移（給 schema 縮小選項用）：需要模組 Edit 權限；系統管理員全部（政策 approval.adminBypassTransitionGroups 開啟時）；其餘依群組。</summary>
    public async Task<IReadOnlyCollection<WorkflowTransition>?> PermittedTransitionsAsync(
        Module module, EffectivePermissions perms, CancellationToken ct)
    {
        if (module.Workflow is not { } wf) return null;
        if (!perms.Can(PermissionAction.Edit)) return [];
        var inputs = await permissions.LoadInputsAsync(user.UserId, module, ct);
        if (inputs is null) return [];
        // 自動轉移任何人都不能手動執行（s2e §4.9「可執行清單」）：伺服器端排除，前端不必自己過濾
        var manual = wf.Transitions.Where(t => t.Auto is null).ToList();
        if (await access.BypassGroupsAsync(inputs, ct)) return manual;
        return manual.Where(t => t.GroupIds.Count == 0 || inputs.GroupIds.Any(t.GroupIds.Contains)).ToList();
    }

    /// <param name="recordId">修改的記錄 Id（新增時 0）：自動轉移的授權只認記錄與方向。</param>
    /// <param name="previous">null 表示新增。</param>
    /// <returns>
    /// 錯誤（鍵為狀態欄位的 Field.Key）；沒有錯回空字典。手動或系統身分執行自動轉移（正反兩方向）回 <see cref="WorkflowCheck.Conflict"/>（409 AutoTransitionManual）。
    /// </returns>
    public async Task<WorkflowCheck> CheckAsync(
        Module module, long recordId, IReadOnlyDictionary<string, JsonElement?>? previous, IReadOnlyDictionary<string, JsonElement?> values, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var result = new WorkflowCheck(errors, null);
        if (module.Workflow is not { } wf) return result;
        var key = wf.StatusFieldKey;
        var now = wf.StateOf(values);

        if (previous is null)
        {
            if (now != wf.InitialOptionId) errors[key] = [messages.Get(locale.Current, MessageText.WorkflowNotInitial)];
            return result;
        }

        // 沒有狀態的既有記錄（狀態機是後來才設定的）視為起始狀態
        var before = wf.StateOf(previous) ?? wf.InitialOptionId;
        if (now == before || (now is null && wf.StateOf(previous) is null)) return result;
        // 自動轉移（s2e §4.9，審查 M1、複審 R1）：排在一般轉移查找之前，正反兩方向都先辨識；只有執行器對這筆記錄、這個方向的授權放行，
        // 手動、系統身分（事件 update 效果、外掛）一律 409，不看 system.Active
        if (now is { } target && wf.AutoPairOf(before, target) is { } pair)
        {
            if (autoGrant.Allows(recordId, before, target)) return result;
            return result with { Conflict = await ManualAutoAsync(module, wf, pair.Transition, ct) };
        }
        if (now is not { } to || wf.Find(before, to) is not { } transition)
        {
            errors[key] = [messages.Get(locale.Current, MessageText.WorkflowNotAllowed)];
            return result;
        }
        // 需簽核的轉移只能走送出端點（簽核設計 §5.3）；系統身分（事件、簽核完成的轉移）交給簽核後盾判斷
        if (!system.Active && transition.Approval is { Required: true })
        {
            errors[key] = [messages.Get(locale.Current, MessageText.ApprovalNeedsSubmit)];
            return result;
        }
        if (transition.GroupIds.Count == 0 || system.Active) return result;   // 事件效果的轉移必須是已定義的，但不檢查群組

        var inputs = await permissions.LoadInputsAsync(user.UserId, module, ct);
        var permitted = inputs is not null && (await access.BypassGroupsAsync(inputs, ct) || inputs.GroupIds.Any(transition.GroupIds.Contains));
        if (!permitted) errors[key] = [messages.Get(locale.Current, MessageText.WorkflowNotPermitted)];
        return result;
    }

    /// <summary>409 AutoTransitionManual：{0} 是轉移名稱「from → to」，{1} 是條件欄位名稱（系統管理員也一樣）。</summary>
    private async Task<ServiceResult> ManualAutoAsync(Module module, Workflow wf, WorkflowTransition t, CancellationToken ct)
    {
        var status = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId);
        string Label(long option) => status?.Options.FirstOrDefault(o => o.Id == option)?.LabelI18n.Resolve(locale.Current) ?? option.ToString();
        var lines = await modules.GetByIdAsync(t.Auto!.LinesModuleId, includeChildren: true, ct);
        var field = lines?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == t.Auto.FieldId);
        var fieldName = field?.LabelI18n.Resolve(locale.Current) ?? "";
        return ServiceResult.Conflict(MessageRef.Of(MessageText.AutoTransitionManual, $"{Label(t.From)} → {Label(t.To)}", fieldName), MessageText.AutoTransitionManual);
    }
}

/// <summary>狀態機檢查的結果：Errors 是以狀態欄位為鍵的 400；Conflict 不為 null 時整筆回它（自動轉移的手動執行，409）。</summary>
public sealed record WorkflowCheck(Dictionary<string, string[]> Errors, ServiceResult? Conflict);
