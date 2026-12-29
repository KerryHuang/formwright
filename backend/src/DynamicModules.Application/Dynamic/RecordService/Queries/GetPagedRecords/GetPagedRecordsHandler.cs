using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Modules;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;

public class GetPagedRecordsHandler(
    IModuleRepository modules, IRecordRepository records, FieldTypeRegistry registry, IBusinessTime time,
    IDynamicAccessGuard guard, ReferenceResolver resolver, AllocationService.DueMarks dueMarks, ConditionViewerSource viewers,
    ScaleFromResolver scales, PlanService.PlanOutputText planOutputs)
    : IRequestHandler<GetPagedRecordsRequest, ServiceResult>
{
    private const int DefaultPagesSize = 10;

    public async Task<ServiceResult> Handle(GetPagedRecordsRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (!module.IsReadable() || ModuleRelations.IsDetail(module))
            return ServiceResult.NotFound(RecordMapper.ModuleNotFound);

        var access = await guard.AuthorizeAsync(module, PermissionAction.Read, ct);
        if (access.Permissions is not { } perms) return access.Denied!;

        var page = request.CurrentPage <= 0 ? 1 : request.CurrentPage;
        var size = request.PagesSize <= 0 ? DefaultPagesSize : Math.Min(request.PagesSize, PagedRequest.MaxPagesSize);
        var errors = new Dictionary<string, string[]>();
        var query = await RecordQueryBuilder.BuildAsync(modules, registry, module, perms, request.Filter, request.SortBy,
            request.SortOrder, request.Q, request.Approval, time.Today, page, size, errors, ct, request.Origin,
            await viewers.GetAsync(ct), request.MineOnly);
        if (query is null) return ServiceResult.Invalid(errors);

        // 依來源篩選要先看得到來源記錄：讀不到和不存在回同一個空結果（不能忽略篩選回全部，也不能讓人藉此確認關聯）
        var (items, total) = query.OriginRecordId is { } originId && await RecordReadGate.ReadAsync(originId, records, modules, guard, ct) is null
            ? ([], 0)
            : await records.QueryAsync(query, ct);
        var refs = await resolver.ResolveAsync(module, perms, items, ct);
        var due = await dueMarks.ForAsync(module, items, perms.HiddenFieldIds, ct);
        var rows = items.Select(r => r.ToResponse(module.Key, perms, module, refs.GetValueOrDefault(r.Id)) with { DueState = due.GetValueOrDefault(r.Id) }).ToList();
        var responses = await planOutputs.ApplyAsync(module, perms, items, rows, ct);
        var shown = new List<DynamicRecordResponse>(responses.Count);
        foreach (var (record, response) in items.Zip(responses)) shown.Add(await scales.WithAmountScalesAsync(module, record, response, null, ct));
        return ServiceResult.Success(new PagedResponse<DynamicRecordResponse>(shown, total, page, size));
    }
}
