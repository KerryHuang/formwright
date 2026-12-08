using System.Text.Json;
using DynamicModules.Application.Dynamic.OpsService.Center;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.WebAPI.Setup;

/// <summary>
/// 精靈完成後留給一般啟動的一次性檔案（D-08）：admin 密碼雜湊與網站名稱，放資料目錄；
/// 一般啟動在 migration 之後套用，兩步都成功才刪檔。只存雜湊，不存明文。
/// O3 §12.7 加回報與更新兩個勾選值：null＝沒給（舊格式的檔案也是），照政策出廠值。
/// </summary>
public sealed record SetupPayload(string PasswordHash, string SiteName, bool? TelemetryEnabled = null, bool? UpdateCheckEnabled = null)
{
    public const string FileName = "setup-pending.json";

    public static SetupPayload? Read(string? dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return null;
        var path = Path.Combine(dataDirectory, FileName);
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<SetupPayload>(File.ReadAllText(path));
    }

    /// <summary>寫檔，權限同設定碼檔（非 Windows 是 0600，建立時就是）。</summary>
    public static void Write(string dataDirectory, SetupPayload payload)
    {
        Directory.CreateDirectory(dataDirectory);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var writer = new StreamWriter(Path.Combine(dataDirectory, FileName), new System.Text.UTF8Encoding(false), options);
        writer.Write(JsonSerializer.Serialize(payload));
    }

    /// <summary>
    /// 套用回報與更新的勾選值（O3 §12.7）：有給的寫成政策值；不論勾不勾都寫 <c>opsCenter.telemetryConsent</c>＝<c>wizard</c>（精靈問過，
    /// 不再發升級客戶的等待期通知）。只改追蹤中的設定，由呼叫端 SaveChanges；存檔成功後再呼叫回傳的動作更新政策快取。
    /// </summary>
    public async Task<Action> ApplyOpsCenterAsync(ISystemSettingRepository settings, CachedSystemPolicy policy, CancellationToken ct)
    {
        var applied = new List<(PolicyDefinition Def, string Value)>();
        foreach (var (def, value) in new[] { (PolicyCatalog.OpsTelemetryEnabled, TelemetryEnabled), (PolicyCatalog.OpsUpdateCheckEnabled, UpdateCheckEnabled) })
        {
            if (value is not { } v) continue;
            var text = v ? "true" : "false";
            await settings.SetAsync(def.SettingKey, text, ct);
            applied.Add((def, text));
        }
        await settings.SetAsync(OpsCenterKeys.TelemetryConsent, OpsCenterKeys.ConsentWizard, ct);
        return () =>
        {
            foreach (var (def, value) in applied) policy.Apply(def, value, policy.NextSequence());
        };
    }

    public static void Delete(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, FileName);
        if (File.Exists(path)) File.Delete(path);
    }
}
