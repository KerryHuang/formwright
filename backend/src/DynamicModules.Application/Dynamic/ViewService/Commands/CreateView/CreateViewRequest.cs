using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.ViewService.Commands.CreateView;

/// <summary>Display 沒送視同 list；看板的 Config 見 <see cref="Domain.Views.RecordBoardConfig"/>（階段 5 設計 §6.5）。</summary>
public record CreateViewRequest(
    string ModuleKey, I18nText Name, bool Shared, List<long> Columns, JsonElement? Filter, List<ViewSort> Sort,
    bool IsDefault, string? Display = null, JsonElement? Config = null, bool MineOnly = false) : IRequest<ServiceResult>, ITransactionalRequest;
