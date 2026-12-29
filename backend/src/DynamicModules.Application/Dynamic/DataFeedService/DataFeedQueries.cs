using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.DataFeedService;

/// <summary>
/// 「匯率自動更新」頁的一個來源（tx1a §7.3、§11.2）：目標模組名稱、來源、啟用與否與排程時點（政策），上次執行的時間與結果；
/// 訊息依讀者語系組好，略過原因依讀者看得到什麼分級（vg1 設計 §5.4）。<see cref="CanRun"/>：對目標模組有編輯權（「立即執行」按鈕）。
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
    DataFeedRunner runner, IMessageCatalog messages, RequestLocale locale, IRecordGate gate, ICurrentUser user, IAccountRepository accounts)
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
        var (skips, error) = await ForReaderAsync(feed, module, FeedMessage.ParseList(run?.SkipReasonsJson), FeedMessage.Parse(run?.Error), ct);
        return new DataFeedResponse(
            feed.Key, feed.App.Key, feed.Feed.Code, feed.Feed.Provider, module.Key, module.NameI18n.Resolve(lc),
            await policies.BoolAsync(PolicyCatalog.DataFeedEnabled, module.Id, ct), await policies.IntAsync(PolicyCatalog.DataFeedRunHour, module.Id, ct),
            await policies.ChoiceAsync(PolicyCatalog.DataFeedPick, module.Id, ct),
            run?.LastStartedUtc, run?.LastFinishedUtc, run?.Result, run?.Written ?? 0, run?.Skipped ?? 0,
            skips.Select(m => m.Resolve(messages, lc)).ToList(), error?.Resolve(messages, lc), run?.ConsecutiveFailures ?? 0, canRun);
    }

    /// <summary>
    /// 執行紀錄存的是完整原因，給人看時才分級（舊紀錄也一樣）：系統管理員看全部；讀得到這個來源用到的每個模組的全部記錄與欄位的人看得到是哪一列，
    /// 但寫入被擋的內層原因（別的守衛說的話）不給；其他人只知道有資料沒寫入。整批沒執行（目標關閉）不含任何記錄的值，照原樣。
    /// </summary>
    private async Task<(IReadOnlyList<FeedMessage> Skips, FeedMessage? Error)> ForReaderAsync(
        DeclaredFeed feed, Module target, IReadOnlyList<FeedMessage> skips, FeedMessage? error, CancellationToken ct)
    {
        if (skips.Count == 0 && error is null) return (skips, error);
        if (await accounts.GetTrackedAsync(user.UserId, ct) is { IsActive: true, IsSystemAdmin: true }) return (skips, error);
        if (await SeesAllAsync(feed, target, ct))
            return (skips.Select(m => m.Key == MessageText.DataFeedRowRejected ? FeedMessage.Of(MessageText.DataFeedRowSkipped, m.Args.FirstOrDefault() ?? "") : m).ToList(), error);
        var hidden = FeedMessage.Of(MessageText.DataFeedSkipHidden);
        return (skips.All(m => m.Key == MessageText.DataFeedTargetClosed) ? skips : [hidden],
            error?.Key is MessageText.DataFeedBaseMismatch ? hidden : error);
    }

    /// <summary>來源宣告用到的欄位（寫入的、依代碼查找的、乘數、本位幣）讀者全部看得到，而且那些模組的資料範圍都不限；宣告解讀不了當成看不到。</summary>
    private async Task<bool> SeesAllAsync(DeclaredFeed feed, Module target, CancellationToken ct)
    {
        var bindings = await apps.GetBindingsAsync(feed.App.Id, ct);
        var moduleIds = feed.App.Modules.ToDictionary(m => m.Code, m => m.ModuleId, StringComparer.Ordinal);
        var used = new List<FeedFieldRef?>();
        foreach (var (code, raw) in feed.Feed.Map)
        {
            if (FeedMapping.Parse(code, raw) is not { } mapping) return false;
            used.Add(new FeedFieldRef(feed.Feed.Module, code));
            if (mapping.Lookup is { } lookup) used.Add(FeedFieldRef.Parse(lookup, feed.App.Key));
            if (mapping.Multiply is { } multiply) used.Add(FeedFieldRef.Parse(multiply, feed.App.Key));
        }
        if (feed.Feed.Base is { } declared) used.AddRange([FeedFieldRef.Parse(declared.Flagged, feed.App.Key), FeedFieldRef.Parse(declared.Value, feed.App.Key)]);
        if (used.Any(r => r is null)) return false;
        foreach (var group in used.GroupBy(r => r!.Module, StringComparer.Ordinal))
        {
            var module = group.Key == feed.Feed.Module ? target
                : moduleIds.TryGetValue(group.Key, out var id) ? await modules.GetByIdAsync(id, includeChildren: true, ct) : null;
            // 查到的記錄會以標題出現在原因裡
            if (module is null || await gate.OpenAsync(module, ct) is not { Unrestricted: true, TitleVisible: true } view) return false;
            foreach (var r in group)
                if (!bindings.Fields.TryGetValue(r!.Qualified, out var fieldId)
                    || module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId) is not { } field || !view.CanSee(field)) return false;
        }
        return true;
    }
}
