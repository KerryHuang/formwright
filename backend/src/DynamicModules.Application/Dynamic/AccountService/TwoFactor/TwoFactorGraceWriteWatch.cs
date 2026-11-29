using DynamicModules.Application.Dynamic.OpsService;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Ops;

namespace DynamicModules.Application.Dynamic.AccountService.TwoFactor;

/// <summary>
/// 寬限起點寫入的連續失敗計數（記憶體、單一實例）：寫不進去時寬限會一直從當下算、人不會被擋（§27 已知限制），
/// 連續 <see cref="Threshold"/> 次起交給維運收件匣開事件（#108）。收件匣不擋請求，資料庫寫不進去時每 5 秒重試。
/// </summary>
public sealed class TwoFactorGraceWriteWatch(IIncidentInbox inbox, IOpsEnvironment env, TimeProvider time)
{
    /// <summary>技術限制（§22）：單次忙碌不算異常。</summary>
    public const int Threshold = 3;
    public const string Code = "infra.graceStartWriteFailed";

    private int _failures;

    public void Succeeded() => Interlocked.Exchange(ref _failures, 0);

    public void Failed()
    {
        if (Interlocked.Increment(ref _failures) < Threshold) return;
        inbox.Post(new IncidentSignal
        {
            Fingerprint = ErrorFingerprint.ForInfra("infra", Code), Source = IncidentSource.Server, Category = IncidentCategory.Infra,
            Severity = IncidentSeverity.Warning, Code = Code, TitleKey = IncidentTitles.GraceStartWriteFailed,
            OccurredUtc = time.GetUtcNow().UtcDateTime, Version = env.Version,
        });
    }
}
