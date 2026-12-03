using DynamicModules.Application.Common;
using MediatR;

namespace DynamicModules.Application.Dynamic.AmendService.Queries.GetRecordAmendments;

/// <summary>記錄的變更紀錄清單（s2f 設計 §4.7）；Locale 是顯示文字的語系（同歷程）。</summary>
public record GetRecordAmendmentsRequest(long Id, string? Locale) : IRequest<ServiceResult>;
