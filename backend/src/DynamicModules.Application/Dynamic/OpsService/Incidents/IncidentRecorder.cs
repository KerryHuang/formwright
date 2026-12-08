using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.MailService;
using DynamicModules.Application.Dynamic.OpsService.Alerts;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Ops;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.Extensions.Logging;
using static DynamicModules.Domain.Text.TextCut;

namespace DynamicModules.Application.Dynamic.OpsService.Incidents;

/// <summary>
/// 事件記錄器（維運設計 §17.2.2「轉換與通知」）：只能在呼叫端的交易裡用（交易型請求的 handler 內）。
/// 同指紋沒有列→新增「開啟」；有列且未結→次數＋n、嚴重度依規則升降；有列且已結→重開並標回歸。
/// 全部是條件式更新（<c>WHERE Status = 讀到的狀態</c>），影響 0 列或新增撞唯一鍵就重讀再判斷，最多三次（§17.7）；
/// 順序是「先 ExecuteUpdate、後 SaveChanges 新增」，撞鍵是 SaveChanges 的錯誤、有 savepoint 保護。
/// 通知、寄送佇列與事件同一交易，交易失敗三者都不會出現（不會有「信寄了、事件沒寫」）。
/// 寫入順序不等於發生順序（各實例各自寫、健康檢查補寫；§17.2.12）：比事件現況舊的訊號不改狀態；寄信通道比資料庫已記下的恢復結果
/// （<see cref="RecoveredAtAsync"/>）舊的失敗，照常開啟或回歸後在同一交易結案。
/// </summary>
public sealed class IncidentRecorder(
    IOpsIncidentRepository incidents, OpsNotifier notifier, AlertOutboxWriter alerts, IUnitOfWork uow, IDatabaseErrors errors, TimeProvider time,
    IAlertChannelRepository channels, IMailOutboxRepository mailOutbox, ILogger<IncidentRecorder> logger)
{
    /// <summary>條件式更新的重試次數（技術限制，§17.9）。</summary>
    public const int MaxAttempts = 3;

    public async Task<(IncidentTransition Transition, long? IncidentId)> RecordAsync(IncidentSignal s, CancellationToken ct)
    {
        // 截到資料庫的精度：下面拿它和讀回的 LastSeenUtc、ResolvedUtc 比先後（§17.12 審查修正）
        s = s with { OccurredUtc = StorageTime.ToMicroseconds(s.OccurredUtc) };
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var row = await incidents.FindByFingerprintAsync(s.Fingerprint, ct);
            // 事件已經記到更晚的轉換，這個訊號只留歷史：舊失敗不把已結案的事件當成新的回歸，舊恢復不結掉較晚失敗的事件（§17.2.12）。
            // 健康檢查的舊異常對未結事件也一樣（§17.2.4 第 2 步）；通道的舊失敗若事件未結，仍算進次數
            if (row is not null && s.Source is IncidentSource.Health or IncidentSource.Channel)
            {
                var staleAgainstSeen = (s.Recovered || s.Source == IncidentSource.Health) && row.LastSeenUtc > s.OccurredUtc;
                if (staleAgainstSeen || row.ResolvedUtc > s.OccurredUtc) return (IncidentTransition.History, row.Id);
            }

            if (s.Recovered)
            {
                if (row is null || row.Status == IncidentStatus.Resolved) return (IncidentTransition.None, row?.Id);
                if (await incidents.TryResolveAsync(row.Id, row.Status, IncidentResolvedReason.Recovered, null, s.OccurredUtc, ct))
                    return (IncidentTransition.Resolved, row.Id);
                continue;
            }

            // 比已記下的恢復結果舊的失敗：這次中斷已經結束
            var recoveredAt = s.Recovered ? null : await RecoveredAtAsync(s, ct);
            var over = recoveredAt > s.OccurredUtc;
            var bump = new IncidentBump(s.Count, s.OccurredUtc, s.Version, s.RequestId, s.Severity, IncidentTitles.ToJson(s.TitleParams));
            IncidentTransition transition;
            long id;
            if (row is null)
            {
                var created = New(s);
                incidents.Add(created);
                try
                {
                    await uow.CommitAsync(ct);
                }
                catch (Exception e) when (errors.IsUniqueViolation(e))
                {
                    // 別的實例剛新增同一個指紋：拿掉這列、重讀後改走更新
                    incidents.Detach(created);
                    continue;
                }
                (transition, id) = (IncidentTransition.Opened, created.Id);
            }
            else if (row.Status == IncidentStatus.Resolved)
            {
                if (!await incidents.TryRegressAsync(row.Id, bump, ct)) continue;
                (transition, id) = (IncidentTransition.Regressed, row.Id);
            }
            else
            {
                // 嚴重度只有健康檢查類會變（§17.2.2）；升級時退回開啟並再通知，降級只改欄位
                var severity = s.Source == IncidentSource.Health ? s.Severity : row.Severity;
                var escalate = s.Source == IncidentSource.Health && s.Severity > row.Severity;
                if (!await incidents.TryBumpAsync(row.Id, row.Status, bump with { Severity = severity }, escalate, ct)) continue;
                (transition, id) = (escalate ? IncidentTransition.Escalated : IncidentTransition.Updated, row.Id);
            }

            if (s.Sample is { } sample)
            {
                incidents.AddSample(ToSample(id, sample));
                await uow.CommitAsync(ct);
                await incidents.TrimSamplesAsync(id, OpsIncidentSample.MaxPerIncident, ct);
            }
            if (ShouldNotify(s, transition))
            {
                await notifier.NotifyAsync(id, s.TitleKey, s.TitleParams, s.Link, ct, s.Category, s.RuleEditor, s.NotificationKind);
                await incidents.MarkNotifiedAsync(id, time.GetUtcNow().UtcDateTime, ct);
                // 告警信觸發的轉換和站內通知相同（§17.2.6「寄哪些」）
                await alerts.EnqueueAsync(id, MailTransition(s, transition), s.Backfill, ct);
                await uow.CommitAsync(ct);
            }
            // 放在通知之後：通知與告警信照這次轉換處理，事件本身停在已結案。事件還記著比恢復更晚的失敗就不結。
            // 事件列本交易剛寫過（握有列鎖），條件式更新不會落空
            if (over && !(row?.LastSeenUtc >= recoveredAt))
            {
                var current = transition == IncidentTransition.Updated ? row!.Status : IncidentStatus.Open;
                await incidents.TryResolveAsync(id, current, IncidentResolvedReason.Recovered, null, recoveredAt!.Value, ct);
            }
            return (transition, id);
        }
        logger.LogWarning("維運事件 {Fingerprint} 的條件式更新重試 {Attempts} 次仍落空", s.Fingerprint, MaxAttempts);
        throw new InvalidOperationException($"維運事件 {s.Fingerprint} 並行更新重試 {MaxAttempts} 次仍落空");
    }

    /// <summary>
    /// 寄信通道已記下的最後一次寄成功時間（和寄送結果同一交易寫入，所有實例看得到，事件列還沒有時也有）：帳號信看寄送佇列
    /// （清理後仍保留），告警信看通道列。其他來源回 null；健康檢查要取在線實例最糟者，單看目前投影不能判定恢復（§17.2.12）。
    /// </summary>
    private async Task<DateTime?> RecoveredAtAsync(IncidentSignal s, CancellationToken ct)
    {
        if (s.Source != IncidentSource.Channel) return null;
        var at = s.Code switch
        {
            CompleteMailHandler.ChannelCode => await mailOutbox.LastSentUtcAsync(ct),
            CompleteAlertHandler.ChannelCode => (await channels.GetAsync(AlertChannel.Smtp, ct))?.LastSuccessUtc,
            _ => null,
        };
        return at is { } value ? StorageTime.ToMicroseconds(value) : null;
    }

    /// <summary>新開（警告以上）、回歸、升級會通知；安全類每次發生都通知（O2-U11）；資訊級一律不通知。</summary>
    private static bool ShouldNotify(IncidentSignal s, IncidentTransition t)
    {
        if (s.Severity == IncidentSeverity.Info || s.Quiet) return false;
        if (s.Source == IncidentSource.Security) return t is IncidentTransition.Opened or IncidentTransition.Regressed or IncidentTransition.Updated;
        return t is IncidentTransition.Opened or IncidentTransition.Regressed or IncidentTransition.Escalated;
    }

    /// <summary>佇列列的轉換：安全類同一件事件的後續異動記 <c>occurred</c>（O2-U11）。</summary>
    private static AlertTransition MailTransition(IncidentSignal s, IncidentTransition t) => t switch
    {
        IncidentTransition.Opened => AlertTransition.Opened,
        IncidentTransition.Regressed => AlertTransition.Regressed,
        IncidentTransition.Escalated => AlertTransition.Escalated,
        _ when s.Source == IncidentSource.Security => AlertTransition.Occurred,
        _ => throw new InvalidOperationException($"轉換 {t} 不發通知"),
    };

    private static OpsIncident New(IncidentSignal s) => new()
    {
        Fingerprint = s.Fingerprint, FingerprintVersion = ErrorFingerprint.Version, Source = s.Source, Category = s.Category,
        Severity = s.Severity, Status = IncidentStatus.Open, Code = Cut(s.Code, 100)!, TitleKey = s.TitleKey,
        TitleParamsJson = Cut(IncidentTitles.ToJson(s.TitleParams), OpsIncident.TitleParamsMax),
        NormalizedMessage = Cut(s.NormalizedMessage, OpsIncident.NormalizedMessageMax),
        ModuleKey = Cut(s.ModuleKey, 100), RuleKind = s.RuleKind, RuleId = s.RuleId, Route = Cut(s.Route, 200), Frames = FramesJson(s.Frames),
        OccurrenceCount = s.Count, FirstSeenUtc = s.OccurredUtc, LastSeenUtc = s.OccurredUtc,
        FirstVersion = Cut(s.Version, 50)!, LastVersion = Cut(s.Version, 50)!, LastRequestId = Cut(s.RequestId, 32),
    };

    /// <summary>呼叫框的 JSON 陣列：每個截到 <see cref="OpsIncident.FrameMax"/> 字、最多三個；跳脫後超過欄位上限就從尾端少放（不截斷 JSON）。</summary>
    internal static string? FramesJson(IReadOnlyList<string>? frames)
    {
        if (frames is null or { Count: 0 }) return null;
        var list = frames.Take(Domain.Ops.ErrorFingerprint.FrameCount).Select(f => Cut(f, OpsIncident.FrameMax)!).ToList();
        while (list.Count > 0)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(list);
            if (json.Length <= OpsIncident.FramesMax) return json;
            list.RemoveAt(list.Count - 1);
        }
        return null;
    }

    private static OpsIncidentSample ToSample(long incidentId, IncidentSampleData d) => new()
    {
        IncidentId = incidentId, OccurredUtc = d.OccurredUtc, RequestId = Cut(d.RequestId, 32), UserId = Cut(d.UserId, 50), Version = Cut(d.Version, 50),
        Route = Cut(d.Route, 200), AuditLogId = d.AuditLogId, RawMessage = Cut(d.RawMessage, OpsIncidentSample.RawMessageMax),
        RawStack = Cut(d.RawStack, OpsIncidentSample.RawStackMax), Browser = Cut(d.Browser, 200), Locale = Cut(d.Locale, 20),
    };
}
