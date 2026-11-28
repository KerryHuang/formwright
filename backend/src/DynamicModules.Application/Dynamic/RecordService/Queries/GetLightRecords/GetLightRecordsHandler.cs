using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Queries.GetLightRecords;

/// <summary>
/// 模組記錄的輕量查詢（給參照選擇器）：回傳 Id 與 Title，受 Read 權限與資料範圍限制。
/// 帶了來源模組與欄位時，只列符合該欄位目標狀態守衛的記錄；來源指不到、讀不到時整個拒絕，不退回不篩選的清單。
/// </summary>
public class GetLightRecordsHandler(IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard)
    : IRequestHandler<GetLightRecordsRequest, ServiceResult>
{
    public const int MaxSize = 50;
    public const int DefaultSize = 20;

    public async Task<ServiceResult> Handle(GetLightRecordsRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (!module.IsWritable() || ModuleRelations.IsDetail(module))
            return ServiceResult.NotFound(RecordMapper.ModuleNotFound);
        var access = await guard.AuthorizeAsync(module, PermissionAction.Read, ct);
        if (access.Permissions is not { } perms) return access.Denied!;
        if (!module.TitleVisibleTo(perms)) return ServiceResult.Forbidden();

        FieldValueIn? allowed = null;
        // 空字串也算「有帶」：只要帶了來源參數就一定要指得到
        if (request.SourceModule is not null || request.SourceField is not null)
        {
            var source = await SourceFieldAsync(request.SourceModule, request.SourceField, module, ct);
            if (source.Field is null) return source.Rejected!;
            if (source.Field.Config.RefGuard is { } refGuard) allowed = AllowedValues(module, refGuard);
        }

        var page = Math.Max(request.Page, 1);
        var size = request.Size <= 0 ? DefaultSize : Math.Min(request.Size, MaxSize);
        var keyword = string.IsNullOrWhiteSpace(request.Keyword) ? null : request.Keyword.Trim();
        var (items, total) = await records.QueryLightAsync(module.Id, keyword, perms.OwnerUserIds, page, size, ct, allowed);
        return ServiceResult.Success(new LightPage(items.Select(i => new LightItem(i.Id.ToString(), i.Title)).ToList(), total));
    }

    /// <summary>
    /// 來源欄位要存在、啟用、呼叫端看得到，而且參照的就是這次查的模組；呼叫端要讀得到來源模組（明細模組看表頭的授權）。
    /// </summary>
    private async Task<(Field? Field, ServiceResult? Rejected)> SourceFieldAsync(
        string? moduleKey, string? fieldKey, Module target, CancellationToken ct)
    {
        var notFound = ((Field?)null, ServiceResult.NotFound(RecordMapper.ModuleNotFound));
        if (string.IsNullOrEmpty(moduleKey) || string.IsNullOrEmpty(fieldKey)) return notFound;
        var source = await modules.GetByKeyAsync(moduleKey, includeChildren: true, ct);
        if (source is null || !source.IsReadable()) return notFound;

        AccessResult access;
        if (ModuleRelations.ParentKeyOf(source) is { } parentKey)
        {
            var parent = await modules.GetByKeyAsync(parentKey, includeChildren: true, ct);
            if (parent is null || !parent.IsReadable()) return notFound;
            access = await guard.AuthorizeDetailAsync(parent, source, PermissionAction.Read, ct);
        }
        else access = await guard.AuthorizeAsync(source, PermissionAction.Read, ct);
        if (access.Permissions is not { } perms) return (null, access.Denied);

        var field = source.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Key == fieldKey);
        return field is { Type: FieldType.Reference, Status: FieldStatus.Active, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } refTarget }
               && refTarget.Key == target.Key && perms.CanSee(field)
            ? (field, null)
            : notFound;
    }

    /// <summary>和存檔驗證（ReferenceValidator）同一個判準：守衛欄位已不存在或停用時一筆都不給。</summary>
    private static FieldValueIn AllowedValues(Module target, RefGuardConfig refGuard)
    {
        var status = target.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == refGuard.FieldId && f.Status == FieldStatus.Active);
        return status is null
            ? new FieldValueIn("", [])
            : new FieldValueIn(status.Key, refGuard.OptionIds.Select(o => $"opt_{o}").ToList());
    }
}
