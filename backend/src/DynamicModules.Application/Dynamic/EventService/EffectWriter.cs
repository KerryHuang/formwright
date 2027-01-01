using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 一次操作內的寫入額度：事件效果寫入的記錄數（設計 §4.6 總量上限，政策 event.maxWritesPerRequest）與存檔檢查的分組數（政策 check.maxGroupsPerWrite）。
/// 一般是每個請求一份；匯入的一列連送新增與轉移兩個請求，兩個合計（匯入設計 §5.8，<see cref="SequentialWriter"/>）。第一次使用時讀上限。
/// </summary>
public class EffectBudget(IPolicyReader policies) : IPerRequestState
{
    private int? _max;
    public int Written { get; private set; }
    /// <summary>已讀到的上限（還沒用過時為 null）。</summary>
    public int? Max => _max;

    public async Task<bool> TryUseAsync(CancellationToken ct)
    {
        _max ??= await policies.IntAsync(PolicyCatalog.EventMaxWritesPerRequest, null, ct);
        if (++Written <= _max) return true;
        Refused = true;
        return false;
    }

    /// <summary>這次請求有寫入因為超過上限被拒過（外掛效果重建錯誤時會丟掉代碼，計畫執行靠它辨認，s4p4）。</summary>
    public bool Refused { get; private set; }

    private int _checkGroups;

    /// <summary>這次又要求值 <paramref name="count"/> 組，回累計的組數；上限由 <c>CheckStage</c> 比。</summary>
    public int AddCheckGroups(int count) => _checkGroups += count;

    public void Reset() => (Written, Refused, _checkGroups) = (0, false, 0);

    void IPerRequestState.BeginRequest() => Reset();
}

/// <summary>
/// 事件效果的寫入（設計 §4.2）：以系統身分呼叫既有的新增與修改 handler，所以型別正規化、規則、必填、自動編號、索引、歷程都走同一條路，
/// 但不看目標的動作權限、資料範圍與欄位權限；列在 set 裡的欄位視為系統填入。直接呼叫 handler 而不是再送一次 MediatR，所以不會巢狀觸發事件階段。
/// </summary>
public class EffectWriter(
    IModuleRepository modules, IRecordRepository records, ISystemIdentity system, EffectBudget budget,
    IRequestHandler<CreateRecordRequest, ServiceResult> create, IRequestHandler<UpdateRecordRequest, ServiceResult> update,
    IRequestHandler<RecordService.Commands.DeleteRecord.DeleteRecordRequest, ServiceResult> delete, WorkflowService.StateEditGate stateEdit)
{
    /// <param name="mirrors">值是照原分錄鏡像的（沖銷效果），不重驗上層過濾。</param>
    /// <param name="requiredMissing">有給時收集「必填卻沒有值」的欄位鍵。</param>
    public async Task<ServiceResult> CreateAsync(
        string ownerUserId, string moduleKey, Dictionary<string, JsonElement?> values,
        Dictionary<string, List<DetailRowInput>>? details, CancellationToken ct, bool mirrors = false, ISet<string>? requiredMissing = null)
    {
        if (!await budget.TryUseAsync(ct)) return ServiceResult.Conflict(EventMessages.TooManyWrites(budget.Max!.Value), EventMessages.WriteLimitCode);
        using var _ = system.Enter(ownerUserId);
        return await create.Handle(new CreateRecordRequest(moduleKey, values, null, details, values.Keys.ToHashSet(), mirrors, requiredMissing), ct);
    }

    /// <param name="requiredMissing">有給時收集「必填卻沒有值」的欄位鍵。</param>
    public async Task<ServiceResult> UpdateAsync(long recordId, Dictionary<string, JsonElement?> values, CancellationToken ct, ISet<string>? requiredMissing = null)
    {
        if (!await budget.TryUseAsync(ct)) return ServiceResult.Conflict(EventMessages.TooManyWrites(budget.Max!.Value), EventMessages.WriteLimitCode);
        var record = await records.GetAsync(recordId, ct);
        if (record is null) return ServiceResult.Conflict("找不到要更新的目標記錄（可能已被刪除）");
        var module = await modules.GetByIdAsync(record.ModuleId, includeChildren: true, ct);
        if (module?.Workflow is { } wf && values.Keys.Any(k => k != wf.StatusFieldKey)
            && wf.IsLocked(RecordService.RecordValueProcessor.Parse(record.ValuesJson)))
            return await LockedTargetAsync(module, record, ct);
        using var _ = system.Enter(null);
        return await update.Handle(new UpdateRecordRequest(recordId, values, record.RowVersion, null, values.Keys.ToHashSet()) { RequiredMissing = requiredMissing }, ct);
    }

    /// <summary>
    /// 依追溯同步來源自己的明細（s4p2 K-05）：以系統身分修改來源記錄，只送明細的新增、修改、刪除；占一個寫入額度。
    /// 來源在唯讀狀態時擋下（同 <see cref="UpdateAsync"/>）。
    /// </summary>
    public async Task<ServiceResult> SyncDetailsAsync(long recordId, string detailModuleKey, List<DetailRowInput> rows, CancellationToken ct)
    {
        if (!await budget.TryUseAsync(ct)) return ServiceResult.Conflict(EventMessages.TooManyWrites(budget.Max!.Value), EventMessages.WriteLimitCode);
        var record = await records.GetAsync(recordId, ct);
        if (record is null) return ServiceResult.Conflict("找不到要更新的目標記錄（可能已被刪除）");
        var module = await modules.GetByIdAsync(record.ModuleId, includeChildren: true, ct);
        if (module?.Workflow is { } wf && wf.IsLocked(RecordService.RecordValueProcessor.Parse(record.ValuesJson)))
            return await LockedTargetAsync(module, record, ct);
        using var _ = system.Enter(null);
        return await update.Handle(new UpdateRecordRequest(recordId, new Dictionary<string, JsonElement?>(), record.RowVersion,
            new Dictionary<string, List<DetailRowInput>> { [detailModuleKey] = rows }, new HashSet<string>()), ct);
    }

    /// <summary>刪除事件建立的記錄（s3c K-01 非流水帳沖銷）：走一般刪除流程（明細跟著表頭刪），以系統身分執行，占寫入額度。</summary>
    public async Task<ServiceResult> DeleteAsync(string ownerUserId, long recordId, string rowVersion, CancellationToken ct)
    {
        if (!await budget.TryUseAsync(ct)) return ServiceResult.Conflict(EventMessages.TooManyWrites(budget.Max!.Value), EventMessages.WriteLimitCode);
        using var _ = system.Enter(ownerUserId);
        return await delete.Handle(new RecordService.Commands.DeleteRecord.DeleteRecordRequest(recordId, rowVersion) { Origin = RecordDeleteBatch.EffectOrigin }, ct);
    }

    /// <summary>
    /// 目標處於唯讀狀態：訊息回給觸發者，觸發者看不到目標單或它的狀態時只回通用訊息（#550，判斷在進入系統身分之前，且以原操作者為準）；
    /// 排程、背景觸發沒有使用者時照舊。
    /// </summary>
    private async Task<ServiceResult> LockedTargetAsync(Module module, Record record, CancellationToken ct) =>
        await stateEdit.StatusVisibleAsync(module, record, ct)
            ? ServiceResult.Conflict("目標記錄處於唯讀狀態，無法更新")
            : ServiceResult.Conflict(MessageRef.Of(MessageText.RecordReadOnly));

    /// <summary>給外掛的寫入器：只放行宣告過的（模組，新增或更新）。</summary>
    public IEffectWriter Restrict(IReadOnlyList<EffectWrite> declared, string ownerUserId) => new Restricted(this, declared, ownerUserId, records, modules);

    private sealed class Restricted(
        EffectWriter inner, IReadOnlyList<EffectWrite> declared, string ownerUserId, IRecordRepository records, IModuleRepository modules)
        : IEffectWriter
    {
        public Task<ServiceResult> CreateAsync(string moduleKey, Dictionary<string, JsonElement?> values, CancellationToken ct) =>
            declared.Any(d => d.Create && d.ModuleKey == moduleKey)
                ? inner.CreateAsync(ownerUserId, moduleKey, values, null, ct)
                : Task.FromResult(ServiceResult.Conflict($"外掛沒有宣告要新增「{moduleKey}」的記錄，已擋下"));

        public async Task<ServiceResult> UpdateAsync(string moduleKey, long recordId, Dictionary<string, JsonElement?> values, CancellationToken ct)
        {
            var allowed = declared.FirstOrDefault(d => !d.Create && d.ModuleKey == moduleKey);
            if (allowed is null) return ServiceResult.Conflict($"外掛沒有宣告要更新「{moduleKey}」的記錄，已擋下");
            var record = await records.GetAsync(recordId, ct);
            var module = record is null ? null : await modules.GetByIdAsync(record.ModuleId, includeChildren: false, ct);
            if (module is null || module.Key != moduleKey) return ServiceResult.Conflict("記錄不屬於宣告的模組");
            var status = (await modules.GetByIdAsync(module.Id, includeChildren: true, ct))!.Workflow?.StatusFieldKey;
            if (!allowed.TouchesStatus && status is not null && values.ContainsKey(status))
                return ServiceResult.Conflict("外掛沒有宣告要變更狀態欄位，已擋下");
            return await inner.UpdateAsync(recordId, values, ct);
        }
    }
}
