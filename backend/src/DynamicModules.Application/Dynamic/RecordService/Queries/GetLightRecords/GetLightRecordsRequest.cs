using DynamicModules.Application.Common;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Queries.GetLightRecords;

public record GetLightRecordsRequest(
    string ModuleKey, string? Keyword, int Page, int Size, string? SourceModule = null, string? SourceField = null,
    string? ParentValue = null, string? Ids = null, string? ExcludeIds = null) : IRequest<ServiceResult>;
