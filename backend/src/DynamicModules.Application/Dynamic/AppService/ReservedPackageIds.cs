namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 積木包不能用的代號（#571，技術限制）：API 路由 <c>apps/{key}</c> 同一層的固定字，同名的積木包開啟後查單筆會被它蓋掉。
/// 只在匯入時擋；已經在系統裡的照常可用，但不能再匯入新版。<c>EndpointRoutesTests</c> 核對這份清單和實際路由一致。
/// </summary>
public static class ReservedPackageIds
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "packages" };
}
