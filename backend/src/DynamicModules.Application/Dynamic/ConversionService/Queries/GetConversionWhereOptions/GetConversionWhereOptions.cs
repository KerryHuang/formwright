using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ConversionService.Queries.GetConversionWhereOptions;

/// <summary>設計器編輯明細條件（pb1 D-12）時可選的欄位與選項；SourceLineModuleKey 是轉換的來源明細模組。</summary>
public record GetConversionWhereOptionsRequest(string SourceLineModuleKey) : IRequest<ServiceResult>, IDesignerRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

/// <summary>ViaFieldId 為 null 是「明細本身」；其餘每個可當 via 的參照欄位一項，Fields 是它指向模組的啟用中下拉欄位。</summary>
public record ConversionWhereSource(long? ViaFieldId, string Label, List<ConversionWhereField> Fields);

public record ConversionWhereField(long FieldId, string Label, List<ConversionWhereOption> Options);

public record ConversionWhereOption(long OptionId, string Label);

/// <summary>規則與 <see cref="ConversionValidator"/> 的明細條件檢查同一份（<see cref="ConversionValidator.IsWhereVia"/>），能選的就存得進去。</summary>
public class GetConversionWhereOptionsHandler(IModuleRepository modules, RequestLocale locale)
    : IRequestHandler<GetConversionWhereOptionsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetConversionWhereOptionsRequest request, CancellationToken ct)
    {
        var line = await modules.GetByKeyAsync(request.SourceLineModuleKey, includeChildren: true, ct);
        if (line is null || !ModuleRelations.IsDetail(line)) return ServiceResult.NotFound(RecordMapper.ModuleNotFound);

        var result = new List<ConversionWhereSource> { new(null, line.NameI18n.Resolve(locale.Current), EnumFields(line)) };
        foreach (var via in line.Blocks.SelectMany(b => b.Fields).Where(ConversionValidator.IsWhereVia))
        {
            var target = await modules.GetByKeyAsync(via.Config.RefTarget!.Key, includeChildren: true, ct);
            if (target is null || ModuleRelations.IsDetail(target)) continue;
            result.Add(new(via.Id, via.LabelI18n.Resolve(locale.Current), EnumFields(target)));
        }
        return ServiceResult.Success(result);
    }

    private List<ConversionWhereField> EnumFields(Module m) => m.Blocks.SelectMany(b => b.Fields)
        .Where(f => f is { Type: FieldType.Enum, Status: FieldStatus.Active })
        .Select(f => new ConversionWhereField(f.Id, f.LabelI18n.Resolve(locale.Current),
            f.Options.Where(o => o.Active).OrderBy(o => o.Sequence).ThenBy(o => o.Id).Select(o => new ConversionWhereOption(o.Id, o.LabelI18n.Resolve(locale.Current))).ToList()))
        .ToList();
}
