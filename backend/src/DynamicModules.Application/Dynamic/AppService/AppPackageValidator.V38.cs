using DynamicModules.Application.Dynamic.AppService.Data;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 38（gr1，gr1 設計 §5.2、§5.3）：狀態的 editGroups（可修改的群組，K-01）。37 以下帶了整份拒絕（AppJson.Format38KeysInOlderFormat）。
public static partial class AppPackageValidator
{
    public const int EditGroupsFormatVersion = 38;

    /// <summary>
    /// 狀態的 editGroups：唯讀狀態（含取消類、鎖定下游）不能寫；至少一個群組（空清單只會由刪群組、開啟時沒對應產生，套件不能寫）；
    /// 不重複；每個代號都在 groups 宣告。格式不足由 AppJson 先整份擋下，這裡再擋一次（直接呼叫驗證器的路徑）。
    /// </summary>
    private static void Format38Structure(AppPackageData p, IReadOnlySet<string> groupCodes, List<string> errors)
    {
        foreach (var w in p.Workflows.Where(w => w is not null))
            foreach (var s in w.States.Where(s => s?.EditGroups is not null))
            {
                var at = $"workflows[{w.Module}].states[{s.Option}].editGroups";
                if (p.FormatVersion < EditGroupsFormatVersion) { errors.Add($"{at}: formatVersion {EditGroupsFormatVersion} 才支援 editGroups"); continue; }
                var groups = s.EditGroups!;
                if (s.ReadOnly || s.Cancelled == true || s.LocksDownstream == true) errors.Add($"{at}: 唯讀狀態不能再設可修改的群組");
                else if (groups.Count == 0) errors.Add($"{at}: 至少要有一個群組；不限群組時整個拿掉 editGroups");
                else
                {
                    if (groups.Distinct(StringComparer.Ordinal).Count() != groups.Count) errors.Add($"{at}: 群組不能重複");
                    foreach (var g in groups.Where(g => g is null || !groupCodes.Contains(g))) errors.Add($"{at}: 群組 {g} 沒有在 groups 宣告");
                }
            }
    }
}
