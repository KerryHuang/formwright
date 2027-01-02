using DynamicModules.Domain.Authorization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Uploads;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.LedgerService;
using DynamicModules.Application.Dynamic.OpsService.Backup;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.AttachmentService;

public sealed class GetAttachmentSettingsHandler(AttachmentSettings settings, IPolicyReader policies)
    : IRequestHandler<GetAttachmentSettingsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetAttachmentSettingsRequest request, CancellationToken ct) =>
        ServiceResult.Success(new AttachmentSettingsResponse(
            settings.UploadEnabled, settings.UploadEnabled ? null : settings.DisabledReason,
            await policies.IntAsync(PolicyCatalog.AttachmentMaxFileBytes, null, ct),
            await policies.ListAsync(PolicyCatalog.AttachmentAllowedExtensions, null, ct),
            await policies.IntAsync(PolicyCatalog.AttachmentMaxFilesPerField, null, ct)));
}

/// <summary>上傳前的資格檢查結果：通過時帶著後面要用的記錄、模組、欄位與目前的值。</summary>
public sealed record UploadTarget(
    Record Record, Module Module, Field Field, Dictionary<string, JsonElement?> Previous);

/// <summary>
/// 上傳資格：權限、資料範圍、欄位可寫（含規則唯讀與狀態機唯讀狀態）、Closed 模組、環境開關。
/// 不讀請求主體，所以控制器可以在 model binding 收進檔案之前先跑一次；實際上傳時處理器會再跑一次（以最新資料為準）。
/// </summary>
public sealed class AttachmentUploadGate(
    IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, FieldTypeRegistry registry,
    AttachmentSettings settings, IBusinessTime time, IApprovalInstanceRepository instances, ApprovalLockService approvalLock,
    EventFactLock factLock, LedgerGate ledgerGate, PeriodLockService.PeriodLockGuard periodLock, WorkflowService.StateEditGate stateEdit)
{
    public async Task<(ServiceResult? Rejected, UploadTarget? Target)> CheckAsync(long recordId, long fieldId, CancellationToken ct)
    {
        // 看不到這筆（也沒有修改權限）就和不存在相同（#15）；看得到之後才回 Closed 的 409、缺修改權限的 403
        if (await RecordReadGate.ForActionAsync(recordId, PermissionAction.Edit, records, modules, guard, ct) is not { } gate)
            return (RecordReadGate.NotFound(), null);
        var (record, module, access) = gate;
        if (await ModuleGate.RejectUnwritableAsync(module, guard, ct) is { } blocked) return (blocked, null);
        if (access.Permissions is not { } perms) return (access.Denied!, null);
        if (!await records.InScopeAsync(perms, record, ct)) return (RecordReadGate.NotFound(), null);
        // 狀態的可修改群組（gr1 設計 §6）：附件增減就是修改，排在其他鎖之前
        if (await stateEdit.RejectAsync(module, record, ct) is { } stateLocked) return (stateLocked, null);

        var field = module.Blocks.SelectMany(b => b.Fields)
            .FirstOrDefault(f => f.Id == fieldId && f.Status == FieldStatus.Active && f.Type == FieldType.Attachment);
        if (field is null || !perms.CanSee(field)) return (ServiceResult.NotFound(MessageRef.Of(MessageText.AttachmentFieldNotFound)), null);

        var userIds = await modules.ListUserIdsAsync(ct);
        var previous = RecordValueProcessor.Parse(record.ValuesJson);
        var today = time.Today;
        if (RuleEngine.Evaluate(module, previous, previous, registry, userIds, today).ReadOnlyAll)
            return (ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, MessageRef.Of(MessageText.RecordReadOnly)), null);
        if (module.Workflow is { } wf && wf.IsLocked(previous))
            return (ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, MessageRef.Of(MessageText.RecordReadOnly)), null);
        // 簽核中、簽核鎖定、已記帳：附件不能增減。上傳沒有欄位層級的 400 可回，收檔前直接 409（簽核設計 §8.5、§9.3）
        if (await instances.GetPendingByRecordAsync(record.Id, ct) is not null) return (ServiceResult.Conflict(ApprovalMessages.Pending), null);
        if (module.Workflow is { } lockWf && (await approvalLock.ForModuleAsync(module, null, ct)).IsLockedState(lockWf.StateOf(previous)))
            return (ServiceResult.Conflict(ApprovalMessages.AttachmentLocked), null);
        if (PlanService.PlanRunGuard.IsRunLog(module)) return (PlanService.PlanMessages.Immutable(), null);
        // 變更中可增減附件（s2f §4.3）：只豁免事實那一項，記帳類模組照擋
        if ((!AmendService.AmendGate.IsAmending(module.Workflow, previous) && await factLock.IsFrozenAsync(record.Id, ct)) || await ledgerGate.IsLedgerAsync(module, ct))
            return (ServiceResult.Conflict(MessageRef.Of(MessageText.AttachmentPosted)), null);
        // 所屬期間已鎖定（s3b 設計 §4.4）：收檔前 409
        if (await periodLock.RejectLockedAsync(module, record.Id, previous, null, ct) is { } periodLocked) return (periodLocked, null);
        if (!RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, today)(field))
            return (ServiceResult.Invalid(field.Key, "此欄位目前不可修改"), null);

        if (!(settings.UploadEnabled || ServerUploadScope.Active)) return (UploadDisabled(settings), null);
        return (null, new UploadTarget(record, module, field, previous));
    }

    public static ServiceResult UploadDisabled(AttachmentSettings settings) =>
        ServiceResult.Conflict(settings.DisabledReason is { Length: > 0 } reason
            ? $"{AttachmentRules.UploadDisabledPrefix}：{reason}" : AttachmentRules.UploadDisabledPrefix);
}

/// <summary>
/// 控制器在收進請求主體之前先問：這個人現在能不能對這個欄位上傳？只做檢查，不寫入。
/// 通過時回該模組的 <see cref="UploadBodyLimit"/>（主體上限要看模組，所以必須先知道記錄屬於哪個模組）。
/// </summary>
public sealed class CheckAttachmentUploadHandler(AttachmentUploadGate gate, IPolicyReader policies)
    : IRequestHandler<CheckAttachmentUploadRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CheckAttachmentUploadRequest request, CancellationToken ct)
    {
        var (rejected, target) = await gate.CheckAsync(request.RecordId, request.FieldId, ct);
        if (rejected is not null) return rejected;
        return ServiceResult.Success(new UploadBodyLimit(
            await policies.IntAsync(PolicyCatalog.AttachmentMaxFileBytes, target!.Module.Id, ct), 1));
    }
}

/// <summary>
/// 上傳：先過資格檢查（<see cref="AttachmentUploadGate"/>），再驗檔名、副檔名白名單、大小與數量，
/// 最後把檔案描述寫進記錄的值（走歷程與 RowVersion）。檔案先寫、值後寫：值寫入失敗時刪除剛寫的檔案；
/// 寫入後的階段（後盾、事件、檢查）以結果回報失敗時，handler 看不到，由控制器呼叫 <see cref="AttachmentUploadTracker.DeleteAll"/> 清檔。
/// </summary>
public sealed class UploadAttachmentHandler(
    AttachmentUploadGate gate, IAttachmentStore store, IPolicyReader policies, RecordHistoryWriter history, IUnitOfWork uow,
    ICurrentUser user, IBusinessTime time, AttachmentUploadTracker tracker) : IRequestHandler<UploadAttachmentRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UploadAttachmentRequest request, CancellationToken ct)
    {
        var (rejected, target) = await gate.CheckAsync(request.RecordId, request.FieldId, ct);
        if (rejected is not null) return rejected;
        var (record, module, field, previous) = target!;

        var name = AttachmentRules.CleanName(request.FileName);
        if (name is null) return ServiceResult.Invalid(field.Key, AttachmentRules.NameRequired);
        var ext = AttachmentRules.ExtensionOf(name);
        if (ext is null || !await AttachmentRules.IsAllowedAsync(policies, ext, ct)) return ServiceResult.Invalid(field.Key, AttachmentRules.ExtensionRejected);

        var existing = AttachmentValue.Parse(previous.GetValueOrDefault(field.Key));
        if (existing.Count >= await policies.IntAsync(PolicyCatalog.AttachmentMaxFilesPerField, module.Id, ct))
            return ServiceResult.Invalid(field.Key, AttachmentRules.TooMany);

        var id = Guid.NewGuid().ToString("N");
        var size = await store.SaveAsync(id, request.Content, await policies.IntAsync(PolicyCatalog.AttachmentMaxFileBytes, module.Id, ct), ct);
        if (size is null) return ServiceResult.Invalid(field.Key, AttachmentRules.TooLarge);
        tracker.Track(id);

        try
        {
            var values = new Dictionary<string, JsonElement?>(previous)
            {
                [field.Key] = AttachmentValue.ToJson([.. existing, new AttachmentRef(id, name, size.Value)])
            };
            record.ValuesJson = RecordValueProcessor.Serialize(values);
            history.Updated(record, module, previous, values);
            record.RowVersion = Guid.NewGuid().ToString();
            record.StampModified(user.UserId, time.Now);
            await uow.CommitAsync(ct);
            return ServiceResult.Created(new UploadedAttachment(id, name, size.Value, record.RowVersion));
        }
        catch
        {
            // 檔案先寫、記錄後寫：記錄寫入失敗（含 RowVersion 競爭）時把剛寫的檔案收掉，不留孤兒
            store.Delete(id);
            throw;
        }
    }
}

/// <summary>
/// 下載：和讀取記錄同一套檢查（模組可讀、Read 權限、資料範圍、欄位看得到），檔案必須是這筆記錄這個欄位目前的值裡列出的；
/// 軟刪除的記錄、被移除的檔案、看不到的欄位都一律回找不到。Closed 模組可以下載。
/// </summary>
public sealed class DownloadAttachmentHandler(
    IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, IAttachmentStore store,
    ApprovalService.ApprovalReadGrant grant, ApprovalService.ApprovalReader approvals)
    : IRequestHandler<DownloadAttachmentRequest, ServiceResult>
{
    private static readonly MessageRef FileNotFound = MessageRef.Of(MessageText.AttachmentNotFound);

    public async Task<ServiceResult> Handle(DownloadAttachmentRequest request, CancellationToken ct)
    {
        var record = await records.GetAsync(request.RecordId, ct);
        if (record is null) return ServiceResult.NotFound(RecordMapper.RecordNotFound);
        var module = await modules.GetByIdAsync(record.ModuleId, includeChildren: true, ct);
        if (!module.IsReadable() || ModuleRelations.IsDetail(module)) return ServiceResult.NotFound(RecordMapper.RecordNotFound);
        var access = await guard.AuthorizeAsync(module, PermissionAction.Read, ct);
        var perms = access.Permissions;
        // 一般讀取權時，檔案清單只採範圍判斷那一次查詢讀到的值（#539）；臨時讀取權不看範圍，改用授權後比對過版本的那次讀取
        if (perms is not null && await records.ReadInScopeAsync(perms, record, ct) is { } seen) record = seen;
        else
        {
            // 簽核人的臨時讀取權（簽核設計 §10.1），規則同單筆讀取（含未參與者回與不存在相同的 404）
            if (await grant.ForRecordAsync(module, record, ct) is not { } g)
                return perms is null && await approvals.ParticipatesAsync(module, record, ct) ? access.Denied! : ServiceResult.NotFound(RecordMapper.RecordNotFound);
            // 臨時讀取只輸出授權成立時的版本（#539 修正第一輪）：授權判斷之後版本變了就當讀不到
            if (await records.SameVersionAsync(record, ct) is not { } current) return ServiceResult.NotFound(RecordMapper.RecordNotFound);
            (perms, record) = (g, current);
        }

        var field = module.Blocks.SelectMany(b => b.Fields)
            .FirstOrDefault(f => f.Id == request.FieldId && f.Status == FieldStatus.Active && f.Type == FieldType.Attachment);
        if (field is null || !perms.CanSee(field)) return ServiceResult.NotFound(FileNotFound);

        var values = RecordValueProcessor.Parse(record.ValuesJson);
        var file = AttachmentValue.Parse(values.GetValueOrDefault(field.Key)).FirstOrDefault(f => f.Id == request.FileId);
        if (file is null) return ServiceResult.NotFound(FileNotFound);
        var stream = store.OpenRead(file.Id);
        return stream is null ? ServiceResult.NotFound(FileNotFound) : ServiceResult.Success(new AttachmentDownload(stream, file.Name, file.Size));
    }
}

/// <summary>
/// 清孤兒附件：先在鎖外找候選，再分批、每批各自取寫入鎖重讀引用後才刪（#580）。
/// 一次占鎖＝重讀一遍引用＋最多刪 <see cref="BatchSize"/> 個檔；批次之間放開鎖，排隊的存檔可以先做。
/// 自己分批開交易、不是 <see cref="ITransactionalRequest"/>，管理員資格也由這裡每批拿到鎖之後重查（#569）。
/// </summary>
public sealed class SweepAttachmentsHandler(
    IModuleRepository modules, IRecordRepository records, ITaskRepository tasks, IAttachmentStore store, IPolicyReader policies,
    ISystemSettingRepository settings, ITransactionManager transactions, IUnitOfWork uow, ICurrentUser user, IAccountRepository accounts, IDynamicAccessGuard guard,
    IServiceScopeFactory scopes, TimeProvider time, ILogger<SweepAttachmentsHandler> logger)
    : IRequestHandler<SweepAttachmentsRequest, ServiceResult>
{
    /// <summary>一次占鎖最多刪幾個檔（技術限制，不是業務政策）。</summary>
    public const int BatchSize = 200;

    public async Task<ServiceResult> Handle(SweepAttachmentsRequest request, CancellationToken ct)
    {
        // 和備份互斥（備份設計 §5.5、T30）：備份持有 attachments 鎖時回 409，不清；清的過程中鎖由自己的計時續住
        await using var lease = await OpsLockLease.TryAcquireAsync(scopes, OpsLock.Attachments, $"sweep-{Guid.NewGuid():N}", time, BackupLimits.Default, logger, ct);
        if (lease is null) return ServiceResult.Conflict(MessageRef.Of(MessageText.BackupInProgress), "backupInProgress");
        return await SweepAsync(request, lease.Lost, ct);
    }

    private async Task<ServiceResult> SweepAsync(SweepAttachmentsRequest request, CancellationToken lost, CancellationToken ct)
    {
        // 沒帶寬限時用政策 A27；明確傳值（含 0）照參數
        var grace = request.Grace ?? TimeSpan.FromMinutes(await policies.IntAsync(PolicyCatalog.MaintenanceOrphanSweepGraceMinutes, null, ct));
        var cutoff = DateTime.UtcNow - grace;
        var referenced = await ReferencedAsync(ct);
        var files = store.List();
        // 寬限時間內的不動：上傳先寫檔、後寫記錄，剛寫的檔案還沒被參照不算孤兒
        var candidates = files.Where(f => !referenced.Contains(f.Id) && f.LastWriteUtc <= cutoff).ToList();
        var (deleted, kept, failed) = (0, files.Count - candidates.Count, 0);
        uow.Discard();
        foreach (var batch in candidates.Chunk(BatchSize))
        {
            // 讀引用到列舉檔案之間可能有人上傳（寬限 0 時沒有緩衝）：三種上傳都在同一個交易裡寫檔與存引用，
            // 所以在寫入鎖內重讀一次引用，就不會有「檔案在、引用還沒看到」的時候。沒有候選時不占鎖
            await using var tx = await transactions.BeginAsync(ct);
            // 等鎖期間資格可能已被撤銷：停手，剩下的批次都不做（已經刪掉的是撤銷之前做的）
            if (!await SystemAdminCheck.AllowedAsync(request, await accounts.GetAsync(user.UserId, ct), guard, ct))
            {
                logger.LogWarning("Orphan attachment sweep stopped: the caller is no longer a system administrator; {Deleted} files already deleted", deleted);
                return ServiceResult.Forbidden();
            }
            referenced = await ReferencedAsync(ct);
            // 互斥鎖過期被備份接手：不能和它同時動附件，剩下的留給下次
            if (lost.IsCancellationRequested) return ServiceResult.Conflict(MessageRef.Of(MessageText.BackupInProgress), "backupInProgress");
            foreach (var file in batch)
            {
                if (referenced.Contains(file.Id)) { kept++; continue; }
                try
                {
                    if (store.Delete(file.Id)) deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    logger.LogWarning(ex, "Orphan attachment {FileId} could not be deleted; left for the next sweep", file.Id);
                }
            }
            await tx.CommitAsync(ct);
        }
        return ServiceResult.Success(new SweepAttachmentsResult(deleted, kept, failed));
    }

    private async Task<HashSet<string>> ReferencedAsync(CancellationToken ct)
    {
        // 被參照＝任何記錄（含軟刪除，還原後要用）目前的值裡列出，或是未撤回的任務留言的附件，或是客戶 Logo（記在系統設定）。
        // 永久清除的記錄、撤回的留言、刪掉的任務不在名單內，它們的檔案就成了孤兒。
        var referenced = await tasks.ListLiveAttachmentKeysAsync(ct);
        referenced.UnionWith(await BrandService.BrandSettings.LogoFileIdsAsync(settings, ct));
        // 這段在寫入鎖內也會跑：模組一次查完、記錄只串流值欄位，都不追蹤
        foreach (var module in await modules.ListWithFieldsAsync(ct))
        {
            var keys = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Attachment).Select(f => f.Key).ToList();
            if (keys.Count == 0) continue;
            await foreach (var json in records.StreamAllValuesAsync(module.Id, ct))
            {
                using var values = JsonDocument.Parse(json);
                foreach (var key in keys)
                    if (values.RootElement.TryGetProperty(key, out var value))
                        foreach (var f in AttachmentValue.Parse(value)) referenced.Add(f.Id);
            }
        }
        return referenced;
    }
}
