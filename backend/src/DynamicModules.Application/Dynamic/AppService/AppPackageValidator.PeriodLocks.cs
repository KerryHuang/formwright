using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 25（s3b1，期間鎖定 §9.1）：頂層 periodLocks[]。成員只收本套件的非明細模組（D-10），依據欄位是該模組自己的日期或日期時間欄位，
// 未完成狀態是該模組狀態流程的選項，群組是本套件群組；主檔與範本套件不收。23 以下帶了整份拒絕（AppJson）。數量上限讀政策（PackageLimitReader）。
public static partial class AppPackageValidator
{
    public const int PeriodLockFormatVersion = 25;

    /// <summary>格式 26（s3b3）：報表定義的 subtotals、topN；25 以下帶了整份拒絕（AppJson）。</summary>
    public const int ReportStructureFormatVersion = 26;

    /// <summary>格式 27（s3b4）：報表量值的 window 與報表定義的 layout；26 以下帶了整份拒絕（AppJson）。</summary>
    public const int ReportWindowLayoutFormatVersion = 27;

    private static void PeriodLockStructure(AppPackageData p, List<string> errors)
    {
        if (p.PeriodLocks is not { Count: > 0 } locks) return;
        if (p.FormatVersion < PeriodLockFormatVersion) { errors.Add($"periodLocks: formatVersion {PeriodLockFormatVersion} 才支援 periodLocks"); return; }
        if (p.Manifest.IsMaster || p.Manifest.IsTemplate) { errors.Add("periodLocks: 主檔與範本積木包不能宣告期間鎖定組"); return; }
        var own = p.Modules.Where(m => m is not null).ToDictionary(m => m.Code, StringComparer.Ordinal);
        var groups = p.Groups.Where(g => g is not null).Select(g => g.Code).ToHashSet(StringComparer.Ordinal);
        var codes = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < locks.Count; i++)
        {
            if (locks[i] is not { } pl) { errors.Add($"periodLocks[{i}]: 不能是 null"); continue; }
            var at = $"periodLocks[{pl.Code ?? i.ToString(System.Globalization.CultureInfo.InvariantCulture)}]";
            if (!PeriodLockDefinitionValidator.IsValidCode(pl.Code)) errors.Add($"{at}.code: 格式錯誤（英文字母、數字、連字號，2 到 40 字，英文開頭）");
            else if (!codes.Add(pl.Code!)) errors.Add($"{at}.code: 重複");
            if (pl.Name is null || pl.Name.Values.Values.All(string.IsNullOrWhiteSpace)) errors.Add($"{at}.name: 必填");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in pl.Members)
            {
                if (member is null) { errors.Add($"{at}.members: 不能有 null"); continue; }
                var mat = $"{at}.members[{member.Module}]";
                if (member.Module is null || !own.TryGetValue(member.Module, out var module)) { errors.Add($"{mat}: 必須是本積木包自己的模組"); continue; }
                if (!seen.Add(member.Module)) { errors.Add($"{mat}: 重複"); continue; }
                var fields = Fields(module);
                if (fields.Values.Any(f => ConfigString(f.Config, "relation") == "detail")) { errors.Add($"{mat}: 不能是明細模組"); continue; }
                if (member.DateField is null || !fields.TryGetValue(member.DateField, out var date)
                    || date.Type is not (FieldType.Date or FieldType.DateTime)
                    || ConfigObject(date.Config, "fill") is not null || ConfigObject(date.Config, "lookup") is not null || ConfigObject(date.Config, "derivedFrom") is not null)
                    errors.Add($"{mat}.dateField: 必須是 {member.Module} 自己的日期或日期時間欄位（不收公式、帶出）");
                if (member.OpenStates.Count > 0)
                {
                    var wf = p.Workflows.FirstOrDefault(w => w?.Module == member.Module);
                    var states = wf?.States.Where(s => s is not null).Select(s => s.Option).ToHashSet(StringComparer.Ordinal) ?? [];
                    foreach (var state in member.OpenStates.Where(s => s is null || !states.Contains(s)))
                        errors.Add($"{mat}.openStates: {state} 不是 {member.Module} 狀態流程的狀態");
                }
            }
            foreach (var g in pl.LockGroups.Concat(pl.UnlockGroups).Where(g => g is null || !groups.Contains(g)).Distinct())
                errors.Add($"{at}: 群組 {g} 不在本積木包的 groups");
        }

        static Dictionary<string, TemplateField> Fields(TemplateModule m) =>
            m.Blocks.Where(b => b is not null).SelectMany(b => b.Fields).Where(f => f is not null)
                .GroupBy(f => f.Code, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }
}
