using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.WorkflowService;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 13（pb1 轉換核心）：狀態的 cancelled（取消類狀態）。舊格式帶了整份拒絕（TD-01）；
// 取消類要唯讀、不能是起始狀態，規則與設計器存檔共用 WorkflowSaveValidator.CancelledRuleErrors（D-04）。之後同版的新鍵也加在這裡。
public static partial class AppPackageValidator
{
    private const int CancelledFormatVersion = 13;

    private static void Format13Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        foreach (var w in p.Workflows.Where(w => w is not null))
        {
            var wat = $"workflows[{w.Module}]";
            var states = w.States.Where(s => s is not null).ToList();
            if (p.FormatVersion < CancelledFormatVersion)
            {
                foreach (var s in states.Where(s => s.Cancelled is not null))
                    errors.Add($"{wat}.states[{s.Option}].cancelled: formatVersion {CancelledFormatVersion} 才支援 cancelled");
                continue;
            }
            foreach (var (_, key) in WorkflowSaveValidator.CancelledRuleErrors(states.Select(s => (s.ReadOnly, s.Cancelled == true, s.Option == w.Initial))))
                Keyed(errors, refs, key);
        }
    }
}
