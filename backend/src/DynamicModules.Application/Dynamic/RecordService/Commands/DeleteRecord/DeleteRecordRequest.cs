using DynamicModules.Application.Common;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;

public record DeleteRecordRequest(long Id, string RowVersion) : IRequest<ServiceResult>, IRecordWriteRequest
{
    /// <summary>刪除批次的來源（階段 5 設計 §8.1）：只有事件沖銷設成 effect；internal，HTTP 與 MCP 的請求沒有這個參數。</summary>
    internal string Origin { get; init; } = Domain.Entities.Dynamic.RecordDeleteBatch.UserOrigin;
}
