using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 逐列容許比例的範圍守衛（s2f 設計 §8.1）：被 toleranceField 指到的百分比欄位、以及它帶值鏈的來源欄位（主檔上的比例），
/// 寫入後的值要符合 <see cref="ConversionTolerance.IsValid"/>（0～100、小數最多兩位），否則整筆 400、錯誤掛在該欄位。
/// 只檢查這次值有變的記錄（政策調嚴不溯及既有資料）；所有寫入路徑（表單、匯入、轉換、事件）都經日誌，同一處擋。只讀不寫。
/// </summary>
public class TolerancePercentStage(IWriteJournal journal, IModuleRepository modules, ErrorAudience audience) : IWriteStage
{
    public int Order => 9;

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var merged = JournalView.Merge(journal.Entries);
        if (merged.Count == 0) return null;

        var touched = new Dictionary<long, Module>();
        foreach (var id in merged.Select(e => e.ModuleId).Distinct())
            if (await modules.GetByIdAsync(id, includeChildren: true, ct) is { } m
                && m.Blocks.SelectMany(b => b.Fields).Any(f => f.Type == FieldType.Percent)) touched[id] = m;
        if (touched.Count == 0) return null;

        // 受守衛的欄位：各模組 toleranceField 指到的欄位，加上那些欄位帶值鏈的來源欄位
        var all = await modules.ListWithFieldsAsync(ct);
        var byId = all.SelectMany(m => m.Blocks.SelectMany(b => b.Fields)).ToDictionary(f => f.Id);
        var guarded = new HashSet<long>();
        foreach (var f in byId.Values)
            if (f.Config.ToleranceFieldId is { } t && byId.TryGetValue(t, out var pct))
            {
                guarded.Add(t);
                foreach (var link in pct.Config.DefaultChain ?? []) guarded.Add(link.FieldId);
            }
        if (guarded.Count == 0) return null;

        foreach (var entry in merged.Where(e => touched.ContainsKey(e.ModuleId) && !e.AfterDeleted))
        {
            var fields = touched[entry.ModuleId].Blocks.SelectMany(b => b.Fields).Where(f => guarded.Contains(f.Id)).ToList();
            if (fields.Count == 0) continue;
            var after = RecordValueProcessor.Parse(entry.AfterValues);
            var before = entry.BeforeValues is null ? null : RecordValueProcessor.Parse(entry.BeforeValues);
            foreach (var f in fields)
            {
                var value = ConversionLedger.NumberOf(after, f.Key);
                if (before is not null && ConversionLedger.NumberOf(before, f.Key) == value) continue;
                if (!ConversionTolerance.IsValid(value))
                    return await audience.OfOperator(touched[entry.ModuleId], entry).SeesAsync(f, ct)
                        ? ServiceResult.Invalid(f.Key, MessageRef.Of(MessageText.TolerancePercentOutOfRange, f.LabelI18n, ConversionTolerance.MaxPercent))
                        : HiddenReason.Conflict();
            }
        }
        return null;
    }
}
