using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Security;

/// <summary>清單、檢視、報表篩選的讀者（「是我」「帳號啟用中」用，HRM 設計 §8.5）：目前使用者與當下啟用中的帳號。</summary>
public sealed class ConditionViewerSource(ICurrentUser user, IAccountRepository accounts) : IPerRequestState
{
    private ConditionViewer? _cached;

    void IPerRequestState.BeginRequest() => _cached = null;

    public async Task<ConditionViewer> GetAsync(CancellationToken ct) =>
        _cached ??= new ConditionViewer(user.UserId, (await accounts.ListActiveUserIdsAsync(ct)).ToHashSet(StringComparer.Ordinal));
}
