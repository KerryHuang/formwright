using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.DataFeedService;

/// <summary>
/// 「匯率自動更新」頁的一個來源（tx1a §7.3、§11.2）：目標模組名稱、來源、啟用與否與排程時點（政策），上次執行的時間與結果；
/// 訊息依讀者語系組好。<see cref="CanRun"/>：對目標模組有編輯權（「立即執行」按鈕）。
/// </summary>
public sealed record DataFeedResponse(
    string Key, string AppKey, string Code, string Provider, string ModuleKey, string ModuleName, bool Enabled, int RunHour, string Pick,
    DateTime? LastStartedUtc, DateTime? LastFinishedUtc, string? Result, int Written, int Skipped, IReadOnlyList<string> SkipReasons,
    string? Error, int ConsecutiveFailures, bool CanRun);

/// <summary>列出呼叫者看得到目標模組（讀取權）的來源，依應用程式與來源代號排序。</summary>
public sealed record ListDataFeedsRequest : IRequest<ServiceResult>;

/// <summary>立即執行一個來源（不看 dataFeed.enabled 與 runHour）；要對目標模組有編輯權。回執行後的狀態。</summary>
public sealed record RunDataFeedRequest(string Key) : IRequest<ServiceResult>;

public sealed class DataFeedHandlers(
    IAppRepository apps, IModuleRepository modules, IDataFeedRunRepository runs, IDynamicAccessGuard guard, IPolicyReader policies,
    DataFeedRunner runner, IMessageCatalog messages, RequestLocale locale)
    : IRequestHandler<ListDataFeedsRequest, ServiceResult>, IRequestHandler<RunDataFeedRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ListDataFeedsRequest request, CancellationToken ct)
    {
        var state = (await runs.ListAsync(ct)).ToDictionary(r => r.FeedKey, StringComparer.Ordinal);
        var result = new List<DataFeedResponse>();
        foreach (var feed in await DeclaredFeed.ListAsync(apps, ct))
        {
            if (await AccessAsync(feed, ct) is not { CanRead: true } access) continue;
            result.Add(await ToResponseAsync(feed, access.Module, state.GetValueOrDefault(feed.Key), access.CanEdit, ct));
        }
        return ServiceResult.Success(result);
    }

    public async Task<ServiceResult> Handle(RunDataFeedRequest request, CancellationToken ct)
    {
        var feed = (await DeclaredFeed.ListAsync(apps, ct)).FirstOrDefault(f => f.Key == request.Key);
        // 看不到目標模組就和不存在相同；看得到但不能編輯回 403
        if (feed is null || await AccessAsync(feed, ct) is not { CanRead: true } access)
            return ServiceResult.NotFound(MessageRef.Of(MessageText.DataFeedNotFound, request.Key));
        if (!access.CanEdit) return ServiceResult.Forbidden();
        if (await runner.RunAsync(feed, scheduled: false, fence: null, ct) is not { } run)
            return ServiceResult.Conflict(MessageRef.Of(MessageText.DataFeedBusy), DataFeedBusyCode);
        return ServiceResult.Success(await ToResponseAsync(feed, access.Module, run, true, ct));
    }

    /// <summary>同一個來源正在執行（排程或別人的立即執行）時立即執行回的 409 代碼。</summary>
    public const string DataFeedBusyCode = "dataFeedBusy";

    private sealed record Access(Module Module, bool CanRead, bool CanEdit);

    private async Task<Access?> AccessAsync(DeclaredFeed feed, CancellationToken ct)
    {
        if (feed.TargetModuleId is not { } id || await modules.GetByIdAsync(id, includeChildren: true, ct) is not { } module) return null;
        var read = await guard.AuthorizeAsync(module, PermissionAction.Read, ct);
        if (read.Permissions is null) return new Access(module, false, false);
        var edit = await guard.AuthorizeAsync(module, PermissionAction.Edit, ct);
        return new Access(module, true, edit.Permissions is not null);
    }

    private async Task<DataFeedResponse> ToResponseAsync(DeclaredFeed feed, Module module, DataFeedRun? run, bool canRun, CancellationToken ct)
    {
        var lc = locale.Current;
        return new DataFeedResponse(
            feed.Key, feed.App.Key, feed.Feed.Code, feed.Feed.Provider, module.Key, module.NameI18n.Resolve(lc),
            await policies.BoolAsync(PolicyCatalog.DataFeedEnabled, module.Id, ct), await policies.IntAsync(PolicyCatalog.DataFeedRunHour, module.Id, ct),
            await policies.ChoiceAsync(PolicyCatalog.DataFeedPick, module.Id, ct),
            run?.LastStartedUtc, run?.LastFinishedUtc, run?.Result, run?.Written ?? 0, run?.Skipped ?? 0,
            FeedMessage.ParseList(run?.SkipReasonsJson).Select(m => m.Resolve(messages, lc)).ToList(),
            FeedMessage.Parse(run?.Error)?.Resolve(messages, lc), run?.ConsecutiveFailures ?? 0, canRun);
    }
}
