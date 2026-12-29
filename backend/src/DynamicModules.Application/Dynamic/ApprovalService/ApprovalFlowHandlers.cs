using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.ApprovalService;

/// <summary>流程增改共用的驗證：模組、代碼、名稱、目標狀態、優先序、結構驗證、入口約束（設計 §4.4、§5.2）。</summary>
public sealed class ApprovalFlowEditor(
    IApprovalFlowRepository flows, ApprovalDefinitionValidator validator, IPermissionRepository permissions, Common.RequiredTextGuard requiredText,
    Common.RequestLocale requestLocale)
{
    public const string UsedCannotDelete = "流程已被使用，只能停用";
    public const string UsedCannotRetarget = "被使用過的流程不能改目標狀態，請另建流程";

    /// <summary>和 approval-flows 底下的字面路由段衝突的代碼（PUT approval-flows/order 是排序端點）。</summary>
    public static readonly IReadOnlySet<string> ReservedKeys = new HashSet<string> { "order" };

    public static ServiceResult? CheckModule(Module module) =>
        PlanService.PlanRunGuard.Restricted(module, MessageText.PlanSettingApproval, "moduleKey") is { } planRun ? planRun
        : module.Kind != ModuleKind.Standalone || ModuleRelations.IsDetail(module) || module.Workflow is null
            ? ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["moduleKey"] = [MessageRef.Of(MessageText.ApprovalFlowModuleKind)] })
            : null;

    /// <summary>self 是更新中的流程（新增時為 null）；通過時回 null。</summary>
    public async Task<ServiceResult?> ValidateAsync(Module module, ApprovalFlowInput input, ApprovalFlow? self, CancellationToken ct) =>
        (await CheckAsync(module, input, self, ct)).Failure;

    /// <summary>
    /// 同 <see cref="ValidateAsync"/>，通過時另帶警告 W1–W3（鍵加 definition. 前綴）；乾跑驗證與發布用。
    /// 檢查順序：流程列欄位 → 定義 → 優先序唯一 → 入口約束。
    /// </summary>
    public async Task<FlowCheck> CheckAsync(Module module, ApprovalFlowInput input, ApprovalFlow? self, CancellationToken ct)
    {
        var wf = module.Workflow!;
        var errors = RowErrors(wf, input.Key, input.Name, self?.NameI18n, input.ToOptionId, input.Priority);
        if (input.Definition is null) errors.TryAdd("definition", [MessageRef.Of(MessageText.ApprovalDefinitionMissing)]);
        if (errors.Count > 0) return Fail(ServiceResult.Invalid(errors));

        var previous = self?.CurrentVersionId is { } vid ? (await flows.GetVersionAsync(vid, ct))?.Definition : null;
        // 目前版本是流程圖就不能存回關卡格式（U4）：舊的流程對話框存檔一律組 sequence，會靜默把整張圖換成一串關卡
        if (previous is { Shape: ApprovalShapes.Graph } && input.Definition!.Shape != ApprovalShapes.Graph)
            return Fail(ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["definition.shape"] = [MessageRef.Of(MessageText.ApprovalGraphCannotRevert)] }));
        // 定義沒變、而且是從啟用改成停用：定義裡引用的群組或欄位可能已被刪除或停用，這時仍要讓設計者先把流程停下來，所以不重跑定義驗證。啟用時照常驗證。
        var deactivatingOnly = self is { Active: true } && !input.Active && previous is not null && ApprovalDefinitionJson.SameAs(previous, input.Definition!);
        var warnings = new List<ApprovalFlowWarning>();
        if (!deactivatingOnly)
        {
            var (defErrors, defWarnings) = await validator.ValidateWithWarningsAsync(module, wf, input.Definition!, previous, ct);
            foreach (var (k, v) in defErrors) errors.TryAdd($"definition.{k}", v);
            if (errors.Count > 0) return Fail(ServiceResult.Invalid(errors));
            warnings.AddRange(defWarnings.Select(w => w with { Key = $"definition.{w.Key}" }));
        }

        if (await PriorityTakenAsync(module, input.ToOptionId, input.Priority, self, ct) is { } taken) return Fail(taken);

        var current = await flows.ListCurrentByModuleAsync(module.Id, ct);
        var proposed = new ApprovalFlow
        {
            Id = self?.Id ?? 0, Key = input.Key!, NameI18n = input.Name!, ModuleId = module.Id, ToOptionId = input.ToOptionId,
            Priority = input.Priority, Active = input.Active
        };
        var set = current.Where(f => f.Flow.Id != self?.Id).Append(new FlowState(proposed, input.Definition!, 0)).ToList();
        return Constraints(module, set, requestLocale.Current) is { } violation ? Fail(violation) : new FlowCheck(null, warnings);
    }

    /// <summary>
    /// 只檢查流程列欄位（代碼、名稱、目標狀態、優先序與優先序唯一），不碰定義與入口約束：草稿存檔用（草稿只驗格式，§10.8）。
    /// </summary>
    public async Task<ServiceResult?> ValidateRowAsync(Module module, ApprovalFlowInput input, ApprovalFlow? self, CancellationToken ct)
    {
        var errors = RowErrors(module.Workflow!, input.Key, input.Name, self?.NameI18n, input.ToOptionId, input.Priority);
        return errors.Count > 0 ? ServiceResult.Invalid(errors) : await PriorityTakenAsync(module, input.ToOptionId, input.Priority, self, ct);
    }

    /// <summary>被用過的流程不能改目標狀態（簽核設計 §5.2）；沒改或沒用過回 null。</summary>
    public async Task<ServiceResult?> CheckRetargetAsync(ApprovalFlow flow, long toOptionId, CancellationToken ct) =>
        toOptionId != flow.ToOptionId && await flows.IsUsedAsync(flow.Id, ct)
            ? ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["toOptionId"] = [MessageRef.Of(MessageText.ApprovalFlowUsedCannotRetarget)] })
            : null;

    private static FlowCheck Fail(ServiceResult failure) => new(failure, []);

    private Dictionary<string, MessageRef[]> RowErrors(Workflow wf, string? key, I18nText? name, I18nText? storedName, long toOptionId, int priority)
    {
        var errors = new Dictionary<string, MessageRef[]>();
        void Err(string k, MessageRef message) => errors.TryAdd(k, [message]);
        if (!Regex.IsMatch(key ?? "", ModuleRules.ModuleKeyPattern)) Err("key", MessageRef.Of(MessageText.ApprovalFlowKeyFormat));
        else if (ReservedKeys.Contains(key!)) Err("key", MessageRef.Of(MessageText.ApprovalFlowKeyReserved));
        if (requiredText.CheckRef(name, storedName, MessageRef.Of(MessageText.SubjectName)) is { } nameError) Err("name", nameError);
        if (toOptionId == wf.InitialOptionId || wf.States.All(s => s.OptionId != toOptionId))
            Err("toOptionId", MessageRef.Of(MessageText.ApprovalTargetStateInvalid));
        if (priority < 0) Err("priority", MessageRef.Of(MessageText.ApprovalFlowPriorityNegative));
        return errors;
    }

    /// <summary>優先序唯一索引含沒有已發布版本的流程，所以這裡要看全部流程列；入口約束只看已發布的。設計器與升級預覽共用（套件更新設計 T32）。</summary>
    public async Task<ServiceResult?> PriorityTakenAsync(Module module, long toOptionId, int priority, ApprovalFlow? self, CancellationToken ct) =>
        (await flows.ListByModuleAsync(module.Id, ct)).Any(f => f.Flow.Id != self?.Id && f.Flow.ToOptionId == toOptionId && f.Flow.Priority == priority)
            ? ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["priority"] = [MessageRef.Of(MessageText.ApprovalFlowPriorityTaken)] })
            : null;

    /// <summary>流程集合改變後（例如刪除）重算入口約束。</summary>
    public static ServiceResult? Constraints(Module module, IReadOnlyList<FlowState> set, LocaleContext lc)
    {
        var errors = ApprovalConstraints.Validate(module, module.Workflow!, set, lc);
        return errors.Count > 0 ? ServiceResult.Invalid(errors) : null;
    }

    public Task<ApprovalFlowResponse> ResponseAsync(ApprovalFlow f, string moduleKey, CancellationToken ct) =>
        ResponseAsync(f, moduleKey, false, null, ct);

    /// <summary>
    /// includeGraph：只有單筆 GET 帶，目前版本是 sequence 時附上轉換後的直線圖（J64，清單端點不帶）。names：使用者代號 → 顯示名稱，
    /// 清單端點整批解析一次傳進來；沒傳而有草稿修改者時才查。草稿讀不懂（舊格式、壞 JSON）時 Draft 為 null，不丟例外（J65）；DraftRev 是樂觀鎖權杖，發布、捨棄後沒有草稿內容也有值。
    /// </summary>
    public async Task<ApprovalFlowResponse> ResponseAsync(
        ApprovalFlow f, string moduleKey, bool includeGraph, IReadOnlyDictionary<string, string>? names, CancellationToken ct)
    {
        var v = f.CurrentVersionId is { } vid ? await flows.GetVersionAsync(vid, ct) : null;
        var draft = ApprovalFlowDraft.TryParse(f.DraftJson);
        if (f.DraftUpdatedBy is not null) names ??= await NamesAsync(ct);
        return new ApprovalFlowResponse(f.Key, f.NameI18n, moduleKey, f.ToOptionId, f.Priority, f.Active, v?.Version,
            await flows.IsUsedAsync(f.Id, ct), await flows.CountPendingAsync(f.Id, ct), v?.Definition,
            v is not null && await flows.IsVersionUsedAsync(v.Id, ct), draft is null ? null : new ApprovalFlowDraftView(draft.Definition, draft.Layout),
            v?.Id, includeGraph && v is { Definition.Shape: ApprovalShapes.Sequence } ? ApprovalGraphConversion.FromSequence(v.Definition) : null,
            v?.LayoutJson is null ? null : ApprovalFlowLayout.Parse(v.LayoutJson), ApprovalFlowDraft.TokenOf(f.DraftJson),
            f.DraftUpdatedBy, f.DraftUpdatedBy is null ? null : names!.GetValueOrDefault(f.DraftUpdatedBy, f.DraftUpdatedBy), f.DraftUpdatedTime);
    }

    public Task<Dictionary<string, string>> NamesAsync(CancellationToken ct) => ApprovalViews.UserNamesAsync(permissions, ct);
}

public class CreateApprovalFlowHandler(
    IModuleRepository modules, IApprovalFlowRepository flows, ApprovalFlowEditor editor, IUnitOfWork uow, ICurrentUser user, IBusinessTime time)
    : IRequestHandler<CreateApprovalFlowRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CreateApprovalFlowRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound("找不到模組");
        if (ApprovalFlowEditor.CheckModule(module) is { } bad) return bad;
        var input = request.Input;
        if (await editor.ValidateAsync(module, input, null, ct) is { } invalid) return invalid;
        if (await flows.GetByKeyAsync(input.Key, ct) is not null) return ServiceResult.Conflict(ApprovalMessages.FlowKeyTaken);

        var now = time.Now;
        var flow = new ApprovalFlow
        {
            Key = input.Key, NameI18n = input.Name, ModuleId = module.Id, ToOptionId = input.ToOptionId, Priority = input.Priority,
            Active = input.Active
        };
        flow.StampCreated(user.UserId, now);
        flows.Add(flow);
        await uow.CommitAsync(ct);
        var version = new ApprovalFlowVersion { FlowId = flow.Id, Version = 1, Definition = input.Definition, CreatedBy = user.UserId, CreatedTime = now };
        flows.AddVersion(version);
        await uow.CommitAsync(ct);
        flow.CurrentVersionId = version.Id;
        await uow.CommitAsync(ct);
        return ServiceResult.Created(await editor.ResponseAsync(flow, module.Key, ct));
    }
}

public class UpdateApprovalFlowHandler(
    IModuleRepository modules, IApprovalFlowRepository flows, ApprovalFlowEditor editor, IUnitOfWork uow, ICurrentUser user, IBusinessTime time)
    : IRequestHandler<UpdateApprovalFlowRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateApprovalFlowRequest request, CancellationToken ct)
    {
        var flow = await flows.GetByKeyAsync(request.Key, ct);
        if (flow is null) return ServiceResult.NotFound("找不到流程");
        var input = request.Input;
        // 沒有版本的流程：要啟用是 400（先發布，§10.8），其餘維持 fg1 的 409
        if (flow.CurrentVersionId is null)
            return input.Active
                ? ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["active"] = [MessageRef.Of(MessageText.ApprovalFlowNotPublished)] })
                : ServiceResult.Conflict(ApprovalMessages.FlowNotPublished);
        if (input.Key != flow.Key) return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["key"] = [MessageRef.Of(MessageText.ApprovalFlowKeyImmutable)] });
        var module = (await modules.GetByIdAsync(flow.ModuleId, includeChildren: true, ct))!;
        if (ApprovalFlowEditor.CheckModule(module) is { } bad) return bad;
        if (await editor.CheckRetargetAsync(flow, input.ToOptionId, ct) is { } retarget) return retarget;
        if (await editor.ValidateAsync(module, input, flow, ct) is { } invalid) return invalid;

        var now = time.Now;
        var current = (await flows.GetVersionAsync(flow.CurrentVersionId!.Value, ct))!;
        // 目前版本已被用過、而且定義真的改了才開新版本；只改名稱、啟停、優先序不動版本。
        var versionUsed = await flows.IsVersionUsedAsync(current.Id, ct);
        var definitionChanged = !ApprovalDefinitionJson.SameAs(current.Definition, input.Definition);
        // 定義真的改了就換樂觀鎖權杖（原地改定義時 CurrentVersionId 不變，設計頁的舊基準要擋下來）；啟停、改名不換，不造成假衝突
        if (definitionChanged) flow.DraftJson = ApprovalFlowDraft.WithNewRev(flow.DraftJson);
        if (versionUsed && definitionChanged)
        {
            var next = new ApprovalFlowVersion
            {
                FlowId = flow.Id, Version = await flows.MaxVersionAsync(flow.Id, ct) + 1, Definition = input.Definition,
                LayoutJson = ApprovalDraftRules.PruneLayoutJson(current.LayoutJson, input.Definition), CreatedBy = user.UserId, CreatedTime = now
            };
            flows.AddVersion(next);
            await uow.CommitAsync(ct);
            flow.CurrentVersionId = next.Id;
        }
        else if (!versionUsed)
        {
            current.Definition = input.Definition;
            current.LayoutJson = ApprovalDraftRules.PruneLayoutJson(current.LayoutJson, input.Definition);
            current.CreatedBy = user.UserId;
            current.CreatedTime = now;
        }
        flow.NameI18n = input.Name;
        flow.ToOptionId = input.ToOptionId;
        flow.Priority = input.Priority;
        flow.Active = input.Active;
        flow.StampModified(user.UserId, now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(await editor.ResponseAsync(flow, module.Key, ct));
    }
}

public class DeleteApprovalFlowHandler(IModuleRepository modules, IApprovalFlowRepository flows, IUnitOfWork uow, Common.RequestLocale requestLocale)
    : IRequestHandler<DeleteApprovalFlowRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DeleteApprovalFlowRequest request, CancellationToken ct)
    {
        var flow = await flows.GetByKeyAsync(request.Key, ct);
        if (flow is null) return ServiceResult.NotFound("找不到流程");
        if (await flows.IsUsedAsync(flow.Id, ct)) return ServiceResult.Conflict(ApprovalFlowEditor.UsedCannotDelete);
        var module = (await modules.GetByIdAsync(flow.ModuleId, includeChildren: true, ct))!;
        if (module.Workflow is not null)
        {
            var remaining = (await flows.ListCurrentByModuleAsync(module.Id, ct)).Where(f => f.Flow.Id != flow.Id).ToList();
            if (ApprovalFlowEditor.Constraints(module, remaining, requestLocale.Current) is { } invalid) return invalid;
        }
        await flows.RemoveAsync(flow, ct);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }
}

public class ReorderApprovalFlowsHandler(IModuleRepository modules, IApprovalFlowRepository flows, ApprovalFlowEditor editor, IUnitOfWork uow)
    : IRequestHandler<ReorderApprovalFlowsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ReorderApprovalFlowsRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: false, ct);
        if (module is null) return ServiceResult.NotFound("找不到模組");
        var list = await flows.ListByTargetTrackedAsync(module.Id, request.ToOptionId, ct);
        var keys = request.Keys ?? [];
        if (keys.Count != list.Count || keys.Distinct().Count() != keys.Count || !keys.ToHashSet().SetEquals(list.Select(f => f.Key)))
            return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["keys"] = [MessageRef.Of(MessageText.ApprovalFlowOrderKeys)] });

        // 先改成負值再改成 1..n，避開 (ModuleId, ToOptionId, Priority) 唯一索引。
        foreach (var f in list) f.Priority = -f.Priority - 1;
        await uow.CommitAsync(ct);
        var byKey = list.ToDictionary(f => f.Key);
        for (var i = 0; i < keys.Count; i++) byKey[keys[i]].Priority = i + 1;
        await uow.CommitAsync(ct);

        var result = new List<ApprovalFlowResponse>();
        foreach (var k in keys) result.Add(await editor.ResponseAsync(byKey[k], module.Key, ct));
        return ServiceResult.Success(result);
    }
}

public class GetApprovalFlowsHandler(IModuleRepository modules, IApprovalFlowRepository flows, ApprovalFlowEditor editor)
    : IRequestHandler<GetApprovalFlowsRequest, ServiceResult>, IRequestHandler<GetApprovalFlowRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetApprovalFlowsRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: false, ct);
        if (module is null) return ServiceResult.NotFound("找不到模組");
        var result = new List<ApprovalFlowResponse>();
        var list = await flows.ListByModuleAsync(module.Id, ct);
        var names = list.Any(x => x.Flow.DraftUpdatedBy is not null) ? await editor.NamesAsync(ct) : null;
        foreach (var (flow, _) in list) result.Add(await editor.ResponseAsync(flow, module.Key, false, names, ct));
        return ServiceResult.Success((IReadOnlyList<ApprovalFlowResponse>)result);
    }

    public async Task<ServiceResult> Handle(GetApprovalFlowRequest request, CancellationToken ct)
    {
        var moduleKey = await flows.ModuleKeyOfAsync(request.Key, ct);
        var flow = moduleKey is null ? null : await flows.GetByKeyAsync(request.Key, ct);
        return flow is null ? ServiceResult.NotFound("找不到流程") : ServiceResult.Success(await editor.ResponseAsync(flow, moduleKey!, true, null, ct));
    }
}
