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
        // 扣量履約欄位（s2e §4.5 D-F3、審查 M3）：只能由積木包宣告，設計器新建時帶了回 400
        if (request.Designer && input.Definition.Lines?.FulfillsFieldId is not null) return FulfillsLocked();
        // 子表轉換（C-05）只能由積木包宣告（fix2 N11）
        if (request.Designer && input.Definition.Lines?.SubLines is not null) return SubLinesLocked();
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

    internal static ServiceResult FulfillsLocked() =>
        ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["definition.lines.fulfillsFieldId"] = [MessageRef.Of(MessageText.TraceTotalDesignerLocked)] });

    internal static ServiceResult SubLinesLocked() =>
        ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["definition.lines.subLines"] = [MessageRef.Of(MessageText.FieldPackageSettingLocked)] });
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
        // 表頭一致欄位（header.same，s2g2 C-18）同理：設計器可檢視、不編輯，沒帶時保留
        if (input.Definition is { Header: { Same: null } sameHeader } sameDefinition && conversion.Definition.Header.Same is { } keptSame)
            input = input with { Definition = sameDefinition with { Header = sameHeader with { Same = keptSame } } };
        // 扣量履約欄位（s2e §4.5 D-F3、審查 M3）：設計器不能改；沒帶保留原值，帶了且和原值不同（含原本沒有）回 400。積木包升級與整合調和照送的值
        if (request.Designer && input.Definition.Lines is { } inLines)
        {
            var keptFulfills = conversion.Definition.Lines?.FulfillsFieldId;
            if (inLines.FulfillsFieldId is null && keptFulfills is not null)
                input = input with { Definition = input.Definition with { Lines = inLines with { FulfillsFieldId = keptFulfills } } };
            else if (inLines.FulfillsFieldId is not null && inLines.FulfillsFieldId != keptFulfills) return CreateConversionHandler.FulfillsLocked();
        }
        // 改成只轉表頭（Lines 為 null）會連 fulfills 一起清掉，同樣算清除（#205）
        else if (request.Designer && conversion.Definition.Lines?.FulfillsFieldId is not null) return CreateConversionHandler.FulfillsLocked();
        // 子表轉換（C-05）同理（fix2 N11）：現有編輯器重建 lines 時不帶 subLines，沒帶保留；帶了且不同、或改成只轉表頭而清掉都 400
        if (request.Designer)
        {
            var keptSub = conversion.Definition.Lines?.SubLines;
            if (input.Definition.Lines is { } subLinesIn)
            {
                // 明確送 null 是「清掉」，和原值不同就拒絕；只有省略才保留（D-130、最終審查 F契2）
                if (subLinesIn.SubLines is null && request.SubLinesExplicitNull && keptSub is not null) return CreateConversionHandler.SubLinesLocked();
                if (subLinesIn.SubLines is null && keptSub is not null)
                    input = input with { Definition = input.Definition with { Lines = subLinesIn with { SubLines = keptSub } } };
                else if (System.Text.Json.JsonSerializer.Serialize(subLinesIn.SubLines) != System.Text.Json.JsonSerializer.Serialize(keptSub))
                    return CreateConversionHandler.SubLinesLocked();
            }
            else if (keptSub is not null) return CreateConversionHandler.SubLinesLocked();
            // 任一成立的明細條件（s3c K-11）：設計器還沒有編輯畫面，存檔沒帶就保留原值（同 subLines 的省略規則）
            if (input.Definition.Lines is { AnyOf: null } anyIn && conversion.Definition.Lines?.AnyOf is { } keptAny)
                input = input with { Definition = input.Definition with { Lines = anyIn with { AnyOf = keptAny } } };
            // 表頭彙總（s4p1 K-01）：設計器只編分組欄位，沒帶就保留原值；分組清掉時一起拿掉（彙總要有分組才成立）
            if (input.Definition.Lines is { HeaderFromLines: null, GroupBy: not null } fromIn && conversion.Definition.Lines?.HeaderFromLines is { } keptFrom)
                input = input with { Definition = input.Definition with { Lines = fromIn with { HeaderFromLines = keptFrom } } };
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
