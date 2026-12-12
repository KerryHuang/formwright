using DynamicModules.Domain.Authorization;
using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.OpsService.Backup;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.DataFeedService;

/// <summary>執行結果裡的一則訊息：<see cref="MessageText"/> 的鍵與已解析成文字的參數（讀取時依讀者語系組字）。</summary>
public sealed record FeedMessage(string Key, string[] Args)
{
    public static FeedMessage Of(string key, params string[] args) => new(key, args);

    public string Resolve(IMessageCatalog messages, LocaleContext lc) => messages.Get(lc, Key, Args.Cast<object>().ToArray());

    public static string ToJson(FeedMessage m) => JsonSerializer.Serialize(m, Json);

    public static string ToJson(IEnumerable<FeedMessage> list) => JsonSerializer.Serialize(list, Json);

    /// <summary>格式不對回 null（呼叫端當沒有）。</summary>
    public static FeedMessage? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<FeedMessage>(json, Json) is { Key: not null, Args: not null } m ? m : null; }
        catch (JsonException) { return null; }
    }

    public static List<FeedMessage> ParseList(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return (JsonSerializer.Deserialize<List<FeedMessage>>(json, Json) ?? []).Where(m => m is { Key: not null, Args: not null }).ToList(); }
        catch (JsonException) { return []; }
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

/// <summary>一個已開啟應用程式宣告的外部資料來源。Key＝「應用程式 id.來源代號」。</summary>
public sealed record DeclaredFeed(App App, AppFeed Feed)
{
    public string Key => KeyOf(App.Key, Feed.Code);

    /// <summary>
    /// 寫入記錄時的系統身分（記在建立者與修改者）：「feed:應用程式流水號.來源代號」。來源代號最多 30 字，整串不超過使用者代碼欄寬 50；
    /// 不用應用程式 id 是因為它最長 40 字。刪掉應用程式時它的模組與記錄一起刪，流水號不會被別的應用程式沿用到同一批記錄。
    /// </summary>
    public string Identity => $"feed:{App.Id.ToString(CultureInfo.InvariantCulture)}.{Feed.Code}";

    public long? TargetModuleId => App.Modules.FirstOrDefault(m => m.Code == Feed.Module)?.ModuleId;

    public static string KeyOf(string appKey, string code) => $"{appKey}.{code}";

    /// <summary>
    /// 執行鎖的鍵（維運鎖 Dynamic_OpsLock，鍵最長 32 字）：「feed:」加來源鍵 SHA-256 的前 27 個十六進位字。
    /// 排程與立即執行都先取這把鎖，同一個來源同時只有一個執行（避免兩邊各自查無記錄、各自新增）。
    /// </summary>
    public string LockKey => "feed:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Key)))[..27].ToLowerInvariant();

    public static async Task<List<DeclaredFeed>> ListAsync(IAppRepository apps, CancellationToken ct)
    {
        var result = new List<DeclaredFeed>();
        // 宣告損壞（開啟與升級都驗證過，只有直接改資料庫才會）丟例外：排程記失敗、API 回 500，不當成沒有
        foreach (var app in (await apps.ListAsync(ct)).Where(a => !string.IsNullOrWhiteSpace(a.FeedsJson)).OrderBy(a => a.Key, StringComparer.Ordinal))
            result.AddRange(FeedDeclarations.Parse(app.FeedsJson).Select(f => new DeclaredFeed(app, f)));
        return result;
    }
}

/// <summary>
/// 執行一個外部資料來源（tx1a §7）：抓取 → 本位幣比對 → 逐列對應、依 key 新增或更新。
/// 每一列以來源的系統身分各自送一次記錄寫入請求（守衛、檢查、事件、期間鎖定照常），一列被擋只記在略過原因、不影響其他列；
/// 抓取或解析失敗、本位幣不符時一筆都不寫。最後一次修改者不是這個來源的記錄（人工輸入或改過）不覆蓋。
/// </summary>
public sealed class DataFeedRunner(
    IServiceScopeFactory scopes, DataFeedProviderRegistry providers, IAppRepository apps, IModuleRepository modules, IRecordRepository records,
    IDataFeedRunRepository runs, IPolicyReader policies, IBusinessTime time, RequestLocale locale, IMessageCatalog messages,
    DataFeedNotifier notifier, TimeProvider clock, ILogger<DataFeedRunner> logger)
{
    /// <param name="scheduled">排程執行：記下今天已跑（同一天不再排程執行）。手動執行不改這個日期。</param>
    /// <param name="fence">排程工作的租約條件，每送一列寫入前取一次（同其他排程工作）；手動執行是 null。</param>
    /// <returns>同一個來源正在執行（別的排程或立即執行持有執行鎖）時回 null，這次不跑。</returns>
    public async Task<DataFeedRun?> RunAsync(DeclaredFeed declared, bool scheduled, Func<JobLeaseFence>? fence, CancellationToken outer)
    {
        await using var lease = await OpsLockLease.TryAcquireAsync(scopes, declared.LockKey, $"feed-{Guid.NewGuid():N}", clock, BackupLimits.Default, logger, outer);
        if (lease is null) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outer, lease.Lost);
        var ct = linked.Token;
        var previous = await runs.GetAsync(declared.Key, ct);
        var run = new DataFeedRun
        {
            FeedKey = declared.Key, LastRunDate = scheduled ? time.Today : previous?.LastRunDate, LastStartedUtc = clock.GetUtcNow().UtcDateTime,
            ConsecutiveFailures = previous?.ConsecutiveFailures ?? 0,
        };
        var skips = new List<FeedMessage>();
        FeedMessage? failure;
        var target = declared.TargetModuleId is { } id ? await modules.GetByIdAsync(id, includeChildren: true, ct) : null;
        try
        {
            failure = target is null ? FeedMessage.Of(MessageText.DataFeedNotFound, declared.Key) : await ExecuteAsync(declared, target, run, skips, fence, ct);
        }
        catch (DataFeedNotDataException e)
        {
            logger.LogWarning(e, "外部資料來源 {FeedKey} 回傳的不是資料", declared.Key);
            failure = FeedMessage.Of(MessageText.DataFeedNotData);
        }
        // 只有呼叫端真的取消（關機、租約失效）才放行；HttpClient 逾時（TaskCanceledException）照抓取失敗記錄、計次、通知（審查 M1）
        catch (Exception e) when (e is not JobLeaseLostException && !(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            logger.LogWarning(e, "外部資料來源 {FeedKey} 執行失敗", declared.Key);
            failure = FeedMessage.Of(MessageText.DataFeedFetchFailed, JobRunner.Summary(e));
        }
        run.LastFinishedUtc = clock.GetUtcNow().UtcDateTime;
        run.Skipped = skips.Count;
        run.SkipReasonsJson = skips.Count == 0 ? null : FeedMessage.ToJson(skips.Take(DataFeedRun.MaxSkipReasons));
        if (run.Result != DataFeedRun.SkippedResult)
        {
            run.Result = failure is null ? DataFeedRun.Succeeded : DataFeedRun.Failed;
            run.ConsecutiveFailures = failure is null ? 0 : run.ConsecutiveFailures + 1;
        }
        run.Error = failure is null ? null : ErrorJson(failure);
        await runs.SaveAsync(run, ct);
        if (failure is not null && target is not null
            && ShouldNotify(run.ConsecutiveFailures, await policies.IntAsync(PolicyCatalog.DataFeedNotifyAfterFailures, target.Id, ct)))
            await notifier.NotifyAsync(target, run.ConsecutiveFailures, failure, ct);
        return run;
    }

    /// <summary>
    /// 連續失敗次數到門檻、以及之後每再累積一個門檻次數時通知（門檻 3：第 3、6、9 次）。用倍數而不是「等於」：
    /// 失敗途中把門檻調低到已經超過的次數，也不會整段都不通知（審查建議）。
    /// </summary>
    public static bool ShouldNotify(int failures, int threshold) =>
        threshold > 0 && failures >= threshold && (failures - threshold) % threshold == 0;

    /// <returns>失敗原因；成功或略過回 null。</returns>
    private async Task<FeedMessage?> ExecuteAsync(
        DeclaredFeed declared, Module target, DataFeedRun run, List<FeedMessage> skips, Func<JobLeaseFence>? fence, CancellationToken ct)
    {
        var (app, feed) = (declared.App, declared.Feed);
        var lc = locale.SystemDefault;
        // 應用程式（或主檔）關閉、模組不能寫：略過，不算失敗也不通知（§7.3）
        if (app.Status != AppStatus.Open || !target.IsWritable())
        {
            run.Result = DataFeedRun.SkippedResult;
            skips.Add(FeedMessage.Of(MessageText.DataFeedTargetClosed, target.NameI18n.Resolve(lc)));
            return null;
        }
        if (providers.Get(feed.Provider) is not { } provider) return FeedMessage.Of(MessageText.DataFeedProviderUnknown, feed.Provider);

        var bindings = await apps.GetBindingsAsync(app.Id, ct);
        var moduleIds = app.Modules.ToDictionary(m => m.Code, m => m.ModuleId, StringComparer.Ordinal);
        var loaded = new Dictionary<string, Module>(StringComparer.Ordinal) { [feed.Module] = target };
        async Task<Module?> ModuleOf(string code)
        {
            if (loaded.TryGetValue(code, out var m)) return m;
            if (!moduleIds.TryGetValue(code, out var mid) || await modules.GetByIdAsync(mid, includeChildren: true, ct) is not { } found) return null;
            return loaded[code] = found;
        }
        async Task<(Module Module, Field Field)?> FieldOf(FeedFieldRef r)
        {
            if (await ModuleOf(r.Module) is not { } m || !bindings.Fields.TryGetValue($"{r.Module}.{r.Field}", out var fid)) return null;
            return m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fid) is { } f ? (m, f) : null;
        }

        // 本位幣比對（§7.2）：來源只報某一種本位幣時，一定要宣告本位幣所在（驗證器也擋），本位幣記錄要有、而且代碼相同，否則整批不寫
        if (provider.QuoteBase is { } quote)
        {
            if (feed.Base is not { } baseDecl) return FeedMessage.Of(MessageText.DataFeedBaseUndeclared, quote);
            if (FeedFieldRef.Parse(baseDecl.Flagged, app.Key) is not { } flaggedRef || await FieldOf(flaggedRef) is not { } flagged
                || FeedFieldRef.Parse(baseDecl.Value, app.Key) is not { } valueRef || await FieldOf(valueRef) is not { } value)
                return FeedMessage.Of(MessageText.DataFeedNotFound, declared.Key);
            var baseRows = await records.ListWhereValuesInAsync(flagged.Module.Id, [new FieldValueIn(flagged.Field.Key, ["true", "1"])], RecordScope.All, ct);
            var codes = baseRows.Select(r => Text(RecordValueProcessor.Parse(r.ValuesJson).GetValueOrDefault(value.Field.Key))).Where(c => c is not null).ToList();
            if (codes.Count == 0) return FeedMessage.Of(MessageText.DataFeedBaseMissing, flagged.Module.NameI18n.Resolve(lc));
            if (codes.Any(c => !string.Equals(c, quote, StringComparison.OrdinalIgnoreCase)))
                return FeedMessage.Of(MessageText.DataFeedBaseMismatch, quote, string.Join("、", codes));
        }

        // 對應：目標欄位 → (欄位, 來源欄位名, 依代碼找的欄位, 乘數欄位)
        var targetFields = target.Blocks.SelectMany(b => b.Fields).ToList();
        var maps = new List<Mapping>();
        foreach (var (code, raw) in feed.Map)
        {
            if (FeedMapping.Parse(code, raw) is not { } mapping || !bindings.Fields.TryGetValue($"{feed.Module}.{code}", out var fid)
                || targetFields.FirstOrDefault(f => f.Id == fid) is not { } field)
                return FeedMessage.Of(MessageText.DataFeedNotFound, declared.Key);
            (Module Module, Field Field)? lookup = null, multiply = null;
            if (mapping.Lookup is { } l && (FeedFieldRef.Parse(l, app.Key) is not { } lr || (lookup = await FieldOf(lr)) is null))
                return FeedMessage.Of(MessageText.DataFeedNotFound, declared.Key);
            if (mapping.Multiply is { } x && (FeedFieldRef.Parse(x, app.Key) is not { } xr || (multiply = await FieldOf(xr)) is null))
                return FeedMessage.Of(MessageText.DataFeedNotFound, declared.Key);
            maps.Add(new Mapping(code, field, mapping.Value, lookup, multiply));
        }
        var keyCodes = feed.Key.ToHashSet(StringComparer.Ordinal);

        var pick = await policies.ChoiceAsync(PolicyCatalog.DataFeedPick, target.Id, ct);
        var rows = await provider.FetchAsync(new DataFeedFetch(pick, time.Today), ct);

        // 依代碼找記錄：每個查找模組一次載入（只看未刪除的），代碼比對不分大小寫以外的差異
        var lookupRows = new Dictionary<long, Dictionary<string, Record>>();
        foreach (var m in maps.Where(m => m.Lookup is not null))
        {
            var (lm, lf) = m.Lookup!.Value;
            var wanted = rows.Select(r => r.GetValueOrDefault(m.Source)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            var byCode = lookupRows.TryGetValue(lf.Id, out var existing) ? existing : lookupRows[lf.Id] = new Dictionary<string, Record>(StringComparer.Ordinal);
            if (wanted.Count == 0) continue;
            foreach (var r in await records.ListWhereValuesInAsync(lm.Id, [new FieldValueIn(lf.Key, wanted)], RecordScope.All, ct))
                if (Text(RecordValueProcessor.Parse(r.ValuesJson).GetValueOrDefault(lf.Key)) is { } c) byCode.TryAdd(c, r);
        }

        using var acting = ActingScope.Begin(declared.Identity);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var label = string.Join("／", feed.Key.Select(k => maps.First(m => m.Code == k)).Select(m => row.GetValueOrDefault(m.Source) ?? ""));
            var values = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
            var found = new Dictionary<long, Record>();   // 查找模組 → 這一列找到的記錄（乘數用）
            FeedMessage? skip = null;
            foreach (var m in maps.Where(m => m.Lookup is not null))
            {
                var (lm, lf) = m.Lookup!.Value;
                if (row.GetValueOrDefault(m.Source) is not { } code || !lookupRows[lf.Id].TryGetValue(code, out var hit))
                {
                    skip = FeedMessage.Of(MessageText.DataFeedLookupMissing, lm.NameI18n.Resolve(lc), row.GetValueOrDefault(m.Source) ?? "");
                    break;
                }
                found[lm.Id] = hit;
                values[m.Field.Key] = JsonSerializer.SerializeToElement(hit.Id);
            }
            if (skip is null)
                foreach (var m in maps.Where(m => m.Lookup is null))
                {
                    var text = row.GetValueOrDefault(m.Source);
                    if (m.Multiply is { } mul && text is not null)
                    {
                        var (mm, mf) = mul;
                        var factor = found.TryGetValue(mm.Id, out var rec) ? Number(RecordValueProcessor.Parse(rec.ValuesJson).GetValueOrDefault(mf.Key)) : null;
                        // 乘數空白、0 或負數：不寫入（寫 0 會讓單據帶到 0 匯率）
                        if (factor is not > 0 || !decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var n))
                        {
                            skip = FeedMessage.Of(MessageText.DataFeedValueMissing, mm.NameI18n.Resolve(lc), rec?.Title ?? label, mf.LabelI18n.Resolve(lc));
                            break;
                        }
                        // 乘完依目標欄位位數四捨五入（來源的位數加上乘數，不該讓整列被位數擋下）
                        text = Math.Round(n * factor.Value, ScaleOf(m.Field), MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);
                    }
                    values[m.Field.Key] = ToElement(m.Field, text);
                }
            if (skip is not null) { skips.Add(skip); continue; }

            // 依 key 找既有記錄：文字與日期的鍵交給資料庫篩，其餘在記憶體逐欄比對
            var keyMaps = maps.Where(m => keyCodes.Contains(m.Code)).ToList();
            var filters = keyMaps.Where(m => values[m.Field.Key] is { ValueKind: JsonValueKind.String })
                .Select(m => new FieldValueIn(m.Field.Key, [values[m.Field.Key]!.Value.GetString()!])).ToList();
            var existing = (await records.ListWhereValuesInAsync(target.Id, filters, RecordScope.All, ct))
                .FirstOrDefault(r => SameValues(RecordValueProcessor.Parse(r.ValuesJson), values, keyMaps));
            if (existing is not null)
            {
                if ((existing.ModifiedUserId ?? existing.CreatedUserId) != declared.Identity)
                {
                    skips.Add(FeedMessage.Of(MessageText.DataFeedManualKept, label));
                    continue;
                }
                if (SameValues(RecordValueProcessor.Parse(existing.ValuesJson), values, maps)) continue;
            }
            var systemKeys = values.Keys.ToHashSet(StringComparer.Ordinal);
            IRequest<ServiceResult> write = existing is null
                ? new CreateRecordRequest(target.Key, values, SystemKeys: systemKeys)
                : new UpdateRecordRequest(existing.Id, values, existing.RowVersion, SystemKeys: systemKeys);
            await using var scope = scopes.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new ApplyFeedRowRequest(write, fence?.Invoke()), ct);
            if (result.IsSuccess) { run.Written++; continue; }
            if (result is { IsConflict: true, Code: JobLeaseFence.LostCode }) throw new JobLeaseLostException(DataFeedJob.JobKey);
            var reason = result.ErrorsIn(messages, lc).SelectMany(e => e.Value).ToList() is { Count: > 0 } errs
                ? string.Join("；", errs) : result.MessageIn(messages, lc) ?? "";
            skips.Add(FeedMessage.Of(MessageText.DataFeedRowRejected, label, reason));
        }
        return null;
    }

    /// <summary>數字欄位的小數位數（同欄位驗證：整數 0、其餘照設定，沒設定是 2）。</summary>
    private static int ScaleOf(Field field) => field.Type == FieldType.Integer ? 0 : field.Config.Scale ?? 2;

    private sealed record Mapping(string Code, Field Field, string Source, (Module Module, Field Field)? Lookup, (Module Module, Field Field)? Multiply);

    private static bool SameValues(IReadOnlyDictionary<string, JsonElement?> saved, IReadOnlyDictionary<string, JsonElement?> values, IEnumerable<Mapping> maps) =>
        maps.All(m => Same(saved.GetValueOrDefault(m.Field.Key), values.GetValueOrDefault(m.Field.Key)));

    private static bool Same(JsonElement? a, JsonElement? b)
    {
        if (Number(a) is { } x && Number(b) is { } y) return x == y;
        return Text(a) == Text(b);
    }

    private static string? Text(JsonElement? v) => v switch
    {
        { ValueKind: JsonValueKind.String } s => s.GetString(),
        { ValueKind: JsonValueKind.Number } n => n.GetRawText(),
        { ValueKind: JsonValueKind.True } => "true",
        { ValueKind: JsonValueKind.False } => "false",
        _ => null,
    };

    private static decimal? Number(JsonElement? v) => v switch
    {
        { ValueKind: JsonValueKind.Number } n when n.TryGetDecimal(out var d) => d,
        { ValueKind: JsonValueKind.String } s when decimal.TryParse(s.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) => d,
        _ => null,
    };

    /// <summary>來源的文字值轉成欄位值：數字欄位轉數字（轉不了照原文送，由欄位驗證擋），其餘照文字。</summary>
    private static JsonElement? ToElement(Field field, string? text)
    {
        if (text is null) return null;
        if (field.Type is FieldType.Decimal or FieldType.Integer or FieldType.Currency or FieldType.Percent
            && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
            return JsonSerializer.SerializeToElement(d);
        return JsonSerializer.SerializeToElement(text);
    }

    /// <summary>存進 Error 欄（上限 <see cref="ScheduledJob.LastErrorMax"/>）：太長時截短參數，不截 JSON 本身（截斷的 JSON 讀不回來）。</summary>
    private static string ErrorJson(FeedMessage failure)
    {
        var json = FeedMessage.ToJson(failure);
        if (json.Length <= ScheduledJob.LastErrorMax) return json;
        var each = Math.Max(20, (ScheduledJob.LastErrorMax - 100) / Math.Max(1, failure.Args.Length) / 2);
        return FeedMessage.ToJson(failure with { Args = failure.Args.Select(a => a.Length > each ? a[..each] + "…" : a).ToArray() });
    }
}
