using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.WorkflowService;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 15（s2e-a）：狀態的 locksDownstream（鎖定下游，§4.7）。14 以下帶了整份拒絕（fail closed）；
// 旗標的結構規則（規則 1）與設計器存檔共用 StateLockRules。規則 2（規則或檢查讓重開失效）依賴安裝後的欄位 Id，
// 由開啟時的狀態流程存檔（SaveWorkflowRequest → StateLockGuard）把關。之後同版的新鍵也加在這裡。
public static partial class AppPackageValidator
{
    private const int TraceFormatVersion = 15;

    private static void Format15Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        foreach (var w in p.Workflows.Where(w => w is not null))
        {
            var wat = $"workflows[{w.Module}]";
            var states = w.States.Where(s => s is not null).ToList();
            if (p.FormatVersion < TraceFormatVersion)
            {
                foreach (var s in states.Where(s => s.LocksDownstream is not null))
                    errors.Add($"{wat}.states[{s.Option}].locksDownstream: formatVersion {TraceFormatVersion} 才支援 locksDownstream");
                continue;
            }
            if (!states.Any(s => s.LocksDownstream == true)) continue;
            var ids = states.Select((s, i) => (s.Option, Id: (long)i + 1)).GroupBy(x => x.Option).ToDictionary(g => g.Key, g => g.First().Id);
            var shapes = states.Select(s => new StateLockRules.StateShape(ids[s.Option], s.ReadOnly, s.Cancelled == true, s.LocksDownstream == true)).ToList();
            var pairs = w.Transitions.Where(t => t is not null && ids.ContainsKey(t.From) && ids.ContainsKey(t.To))
                .Select(t => (ids[t.From], ids[t.To])).ToList();
            if (StateLockRules.Invalid(shapes, pairs, deadlock: false).Count > 0) Keyed(errors, refs, MessageText.StateLockInvalid);
        }
    }
}
