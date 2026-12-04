using System.Text.Json;
using DynamicModules.Application.Common;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Queries.PreviewRow;

/// <summary>
/// 試算一列的系統帶值，不寫入。ModuleKey 可以是明細模組；Values 只放使用者手動的值，Previous 是保存值（新列 null），
/// ManualKeys 是使用者手改過、值卻和保存值相同的欄位；HeaderValues 是表單目前的表頭值，RecordId 是這一列已存的記錄 Id（新列 null）。
/// </summary>
public record PreviewRowRequest(
    string ModuleKey, Dictionary<string, JsonElement?> Values, Dictionary<string, JsonElement?>? Previous,
    Dictionary<string, JsonElement?>? HeaderValues, long? RecordId,
    HashSet<string>? ManualKeys = null) : IRequest<ServiceResult>;
