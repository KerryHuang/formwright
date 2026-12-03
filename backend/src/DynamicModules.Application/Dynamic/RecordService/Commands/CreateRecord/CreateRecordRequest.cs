using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;

// SystemKeys：值由系統填入（單據轉換）的欄位鍵，不受唯讀限制；只供內部程式使用，HTTP 的請求本文是另一個型別，不會帶進來。
// Mirrors：表頭與明細的 SystemKeys 是照原分錄鏡像的值（沖銷），下層與上層都照抄時不重驗上層過濾；原分錄的上下層關係事後改了也要沖得掉。
// RequiredMissing：有給時收集表頭「必填卻沒有值」的欄位鍵（事件效果分辨錯誤種類用，不比對訊息文字）；只供內部程式使用。

public record CreateRecordRequest(
    string ModuleKey, Dictionary<string, JsonElement?> Values, string? HostKey = null,
    Dictionary<string, List<DetailRowInput>>? Details = null, IReadOnlySet<string>? SystemKeys = null,
    bool Mirrors = false, ISet<string>? RequiredMissing = null)
    : IRequest<ServiceResult>, IRecordWriteRequest;
