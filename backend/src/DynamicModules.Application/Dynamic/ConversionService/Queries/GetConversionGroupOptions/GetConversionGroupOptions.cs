using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Conversions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ConversionService.Queries.GetConversionGroupOptions;

/// <summary>設計器編輯「依欄位分組」（K-01）時可選的來源明細欄位與目標表頭欄位；比照明細條件的候選端點（pb1 D-12）。</summary>
public record GetConversionGroupOptionsRequest(string SourceLineModuleKey, string TargetModuleKey) : IRequest<ServiceResult>, IDesignerRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

/// <summary>Kind 是型別簽章（text、integer、date、user、reference:&lt;目標模組&gt;），來源與目標相同才配得起來；前端只比對它，不另算型別規則。</summary>
public record ConversionGroupField(long FieldId, string Label, string Kind);

/// <summary>ViaFieldId 為 null 是「明細本身」；其餘每個可當 via 的參照欄位一項（只讀一層，同明細條件）。</summary>
public record ConversionGroupSource(long? ViaFieldId, string Label, List<ConversionGroupField> Fields);

/// <summary>MaxKeys 是分組最多幾項（技術限制，單一來源在 Domain 的 ConversionGrouping），前端從這裡取，不另寫一份。</summary>
public record ConversionGroupOptions(List<ConversionGroupSource> Sources, List<ConversionGroupField> Targets, int MaxKeys);

/// <summary>規則與 <see cref="ConversionValidator"/> 的分組檢查同一份（<see cref="ConversionValidator.IsGroupType"/>、<see cref="ConversionValidator.GroupCompatible"/>）。</summary>
public class GetConversionGroupOptionsHandler(IModuleRepository modules, RequestLocale locale)
    : IRequestHandler<GetConversionGroupOptionsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetConversionGroupOptionsRequest request, CancellationToken ct)
    {
        var line = await modules.GetByKeyAsync(request.SourceLineModuleKey, includeChildren: true, ct);
        var target = await modules.GetByKeyAsync(request.TargetModuleKey, includeChildren: true, ct);
        if (line is null || !ModuleRelations.IsDetail(line) || target is null || ModuleRelations.IsDetail(target))
            return ServiceResult.NotFound(RecordMapper.ModuleNotFound);

        var sources = new List<ConversionGroupSource> { new(null, line.NameI18n.Resolve(locale.Current), GroupFields(line)) };
        foreach (var via in line.Blocks.SelectMany(b => b.Fields).Where(ConversionValidator.IsWhereVia))
        {
            var owner = await modules.GetByKeyAsync(via.Config.RefTarget!.Key, includeChildren: true, ct);
            if (owner is null || ModuleRelations.IsDetail(owner)) continue;
            sources.Add(new(via.Id, via.LabelI18n.Resolve(locale.Current), GroupFields(owner)));
        }
        var targets = target.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Status == FieldStatus.Active && ConversionValidator.IsGroupType(f.Type)
                        && (f.Type != FieldType.Reference || f.Config.Relation is null or ReferenceRelation.Lookup))
            .Select(Item).ToList();
        return ServiceResult.Success(new ConversionGroupOptions(sources, targets, ConversionGrouping.MaxKeys));
    }

    private List<ConversionGroupField> GroupFields(Module m) => m.Blocks.SelectMany(b => b.Fields)
        .Where(f => f.Status == FieldStatus.Active && ConversionValidator.IsGroupType(f.Type) && f.Config.Relation is not ReferenceRelation.Detail)
        .Select(Item).ToList();

    private ConversionGroupField Item(Field f) => new(f.Id, f.LabelI18n.Resolve(locale.Current), KindOf(f));

    /// <summary>型別簽章：參照帶目標模組（實體目標帶實體代碼），其他是型別名稱。</summary>
    internal static string KindOf(Field f) => f.Type == FieldType.Reference
        ? $"reference:{f.Config.RefTarget?.Kind}:{f.Config.RefTarget?.Key}"
        : f.Type.ToString().ToLowerInvariant();
}
