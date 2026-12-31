using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.AllocationService;
using DynamicModules.Application.Dynamic.PlanService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>
/// 清單類的回應：同一個視圖讀到的一批記錄，補上參照標題與金額位數，查詢次數不隨筆數成長。
/// 記錄只收 <see cref="VisibleRecord"/>，權限一律取自它的視圖。單筆讀取另外有明細、簽核等內容，不走這裡。
/// </summary>
public class RecordComposer(ReferenceResolver resolver, DueMarks dueMarks, PlanOutputText planOutputs, ScaleFromResolver scales)
{
    /// <param name="marks">另外帶到期標示與計畫的產出單號（記錄清單才有）。</param>
    public async Task<IReadOnlyList<DynamicRecordResponse>> ComposeAsync(
        IModuleView view, IReadOnlyList<VisibleRecord> rows, CancellationToken ct, bool marks = false)
    {
        if (rows.Count == 0) return [];
        if (rows.Any(r => r.View != view)) throw new InvalidOperationException("記錄不是從這個視圖讀的");
        var (module, perms, source) = (view.Module, rows[0].Perms, rows.Select(r => r.SourceRow).ToList());
        var refs = await resolver.ResolveAsync(module, perms, source, ct);
        IReadOnlyList<DynamicRecordResponse> responses = rows.Select(r => r.ToResponse(refs.GetValueOrDefault(r.Id))).ToList();
        if (marks)
        {
            var due = await dueMarks.ForAsync(module, source, perms.HiddenFieldIds, ct);
            responses = await planOutputs.ApplyAsync(module, perms, source, responses.Select(r => r with { DueState = due.GetValueOrDefault(r.Id) }).ToList(), ct);
        }
        // 位數依保存值解（位數來源欄位看不到也照解，位數不是機密），只列回應裡有值的欄位
        var amounts = await scales.AmountScalesAsync(module,
            [.. source.Select((r, i) => new ScaleFromResolver.AmountRow(RecordValueProcessor.Parse(r.ValuesJson), null, responses[i].Values))], ct);
        return responses.Select((r, i) => amounts[i] is { } found ? r with { AmountScales = found } : r).ToList();
    }
}
