using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ConversionService.Commands.SaveConversion;

public class CreateConversionHandler(
    IConversionRepository conversions, IModuleRepository modules, ConversionValidator validator, IUnitOfWork uow,
    ICurrentUser user, IBusinessTime time) : IRequestHandler<CreateConversionRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CreateConversionRequest request, CancellationToken ct)
    {
        var input = request.Input;
        if (await validator.ValidateAsync(input, ct) is { } invalid) return invalid;
        if (await conversions.GetByKeyAsync(input.Key, ct) is not null) return ServiceResult.Conflict("轉換代碼已存在");

        var conversion = new Conversion
        {
            Key = input.Key,
            NameI18n = input.Name,
            SourceModuleId = (await modules.GetByKeyAsync(input.SourceModuleKey, includeChildren: false, ct))!.Id,
            TargetModuleId = (await modules.GetByKeyAsync(input.TargetModuleKey, includeChildren: false, ct))!.Id,
            Active = input.Active,
            Definition = input.Definition
        };
        conversion.StampCreated(user.UserId, time.Now);
        conversions.Add(conversion);
        await uow.CommitAsync(ct);
        return ServiceResult.Created(conversion.ToResponse(input.SourceModuleKey, input.TargetModuleKey));
    }
}

public class UpdateConversionHandler(
    IConversionRepository conversions, ConversionValidator validator, IUnitOfWork uow, ICurrentUser user, IBusinessTime time)
    : IRequestHandler<UpdateConversionRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateConversionRequest request, CancellationToken ct)
    {
        var conversion = await conversions.GetByKeyAsync(request.Key, ct);
        if (conversion is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ConversionNotFound));
        var input = request.Input;
        if (input.Key != conversion.Key) return ServiceResult.Invalid(new Dictionary<string, string[]> { ["key"] = ["轉換代碼不能更改"] });
        // 設計器畫面不編輯固定值（套件的 header.set）：沒帶 set 時保留原本的，帶空陣列才是清掉
        if (input.Definition is { Header: { Set: null } header } definition && conversion.Definition.Header.Set is { } kept)
            input = input with { Definition = definition with { Header = header with { Set = kept } } };
        // 扣量履約欄位（s2e §4.5 D-F3）：設計器不能改；沒帶保留原值，帶了且不同回 400
        if (input.Definition.Lines is { } inLines && conversion.Definition.Lines?.FulfillsFieldId is { } keptFulfills)
        {
            if (inLines.FulfillsFieldId is null) input = input with { Definition = input.Definition with { Lines = inLines with { FulfillsFieldId = keptFulfills } } };
            else if (inLines.FulfillsFieldId != keptFulfills)
                return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["definition.lines.fulfillsFieldId"] = [MessageRef.Of(MessageText.TraceTotalDesignerLocked)] });
        }
        if (await validator.ValidateAsync(input, ct, conversion.NameI18n) is { } invalid) return invalid;

        var modules = await validator.ModulesOfAsync(input, ct);
        if (modules.Source.Id != conversion.SourceModuleId || modules.Target.Id != conversion.TargetModuleId)
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["sourceModuleKey"] = ["來源與目標模組不能更改"] });

        conversion.NameI18n = input.Name;
        conversion.Active = input.Active;
        conversion.Definition = input.Definition;
        conversion.StampModified(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(conversion.ToResponse(modules.Source.Key, modules.Target.Key));
    }
}
