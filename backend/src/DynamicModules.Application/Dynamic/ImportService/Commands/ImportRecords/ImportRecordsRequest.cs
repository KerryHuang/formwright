using DynamicModules.Application.Common;
using MediatR;

namespace DynamicModules.Application.Dynamic.ImportService.Commands.ImportRecords;

/// <summary>
/// 確認匯入（commit=true）：重新解析、驗證整個檔案，再逐列送出和畫面相同的寫入請求，任何一列失敗整批不寫。
/// 它自己不是 <see cref="IRecordWriteRequest"/>：寫入後階段已在每一列的內層請求跑過，外層再跑會讓最後一列的事件重複。
/// </summary>
public record ImportRecordsRequest(string ModuleKey, byte[] Content) : IRequest<ServiceResult>, IIdempotentRequest;
