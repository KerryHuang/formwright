using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Commands.CopyRecord;

/// <summary>複製記錄（s4p2 K-04）：以這筆的表頭與明細建一筆新記錄。</summary>
public record CopyRecordRequest(long Id) : IRequest<ServiceResult>;

/// <summary>
/// 權限＝來源 Read（照一般讀取：資料範圍、隱藏欄位；簽核任務的臨時讀取權不算）＋模組 Add（照一般新增）。
/// 只複製操作者看得到、可以輸入的欄位：自動編號、公式、彙總、附件、唯讀、明細追溯、狀態與 copy.reset 的欄位不帶，
/// 新記錄走一般新增流程（起始狀態、自動編號、帶值、規則、必填都照常）。模組沒開 copy 時 404 RecordCopyNotAllowed。
/// </summary>
public class CopyRecordHandler(IMediator mediator, IModuleRepository modules) : IRequestHandler<CopyRecordRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CopyRecordRequest request, CancellationToken ct)
    {
        var read = await mediator.Send(new GetRecordRequest(request.Id), ct);
        if (!read.IsSuccess) return read;
        var source = (DynamicRecordResponse)read.Data!;
        if (source.ApprovalGrant) return ServiceResult.Forbidden();
        var module = await modules.GetByKeyAsync(source.ModuleKey, includeChildren: true, ct);
        if (module?.Copy is not { Enabled: true } copy || source.HostKey is not null || module.PlanKey is not null)
            return ServiceResult.NotFound(MessageRef.Of(MessageText.RecordCopyNotAllowed), MessageText.RecordCopyNotAllowed);

        var skip = new HashSet<long>(copy.ResetFieldIds);
        if (module.Workflow is { } wf) skip.Add(wf.StatusFieldId);
        var values = Copyable(module, source.Values, skip);
        Dictionary<string, List<DetailRowInput>>? details = null;
        foreach (var (childKey, rows) in source.Details ?? new Dictionary<string, IReadOnlyList<DynamicRecordResponse>>())
        {
            if (await modules.GetByKeyAsync(childKey, includeChildren: true, ct) is not { } child) continue;
            details ??= [];
            details[childKey] = rows.Select(r => new DetailRowInput(null, Copyable(child, r.Values, []), null)).ToList();
        }
        return await mediator.Send(new CreateRecordRequest(module.Key, values, null, details), ct);
    }

    private static Dictionary<string, JsonElement?> Copyable(Module module, Dictionary<string, JsonElement?> values, HashSet<long> skip)
    {
        var result = new Dictionary<string, JsonElement?>();
        foreach (var f in module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active))
        {
            if (skip.Contains(f.Id) || !values.TryGetValue(f.Key, out var v) || v is null or { ValueKind: JsonValueKind.Null }) continue;
            if (f.Type is FieldType.AutoNumber or FieldType.Formula or FieldType.Rollup or FieldType.Attachment) continue;
            if (f.Config.ReadOnly || f.Type == FieldType.Reference && f.Config.Relation is ReferenceRelation.Detail or ReferenceRelation.LineTrace or ReferenceRelation.HeaderTrace)
                continue;
            result[f.Key] = v;
        }
        return result;
    }
}
