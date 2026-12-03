using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AmendService;

/// <summary>
/// 進出變更狀態的寫入階段（s2f 設計 §4.2、§4.5）：看寫入日誌，所以一般存檔、簽核同意、事件效果都走同一段。
/// 第 0 輪（handler 的寫入）由 Order 6 處理；事件效果造成的進出由 <see cref="EventService.EventStage"/> 每輪呼叫 <see cref="ProcessAsync"/>。
/// </summary>
public class AmendmentStage(IWriteJournal journal, IModuleRepository modules, AmendmentRecorder recorder, AmendRequestContext context) : IWriteStage
{
    public int Order => 6;

    public Task<ServiceResult?> RunAsync(CancellationToken ct) => ProcessAsync(JournalView.Merge(journal.Entries), context.Reason, ct);

    /// <summary>事件效果那幾輪用：沒有使用者原因。</summary>
    public Task<ServiceResult?> ProcessAsync(IReadOnlyList<JournalEntry> merged, CancellationToken ct) => ProcessAsync(merged, null, ct);

    private async Task<ServiceResult?> ProcessAsync(IReadOnlyList<JournalEntry> merged, string? reason, CancellationToken ct)
    {
        var modulesById = new Dictionary<long, Module?>();
        foreach (var entry in merged)
        {
            if (entry.Kind != JournalKind.Modified || entry.AfterDeleted || entry.BeforeValues is null) continue;
            if (!modulesById.TryGetValue(entry.ModuleId, out var module))
                modulesById[entry.ModuleId] = module = await modules.GetByIdAsync(entry.ModuleId, includeChildren: true, ct);
            if (module?.Workflow is not { } wf || !wf.States.Any(s => s.Amending is not null)) continue;

            var before = RecordValueProcessor.Parse(entry.BeforeValues);
            var after = RecordValueProcessor.Parse(entry.AfterValues);
            var wasAmending = AmendGate.IsAmending(wf, before);
            var isAmending = AmendGate.IsAmending(wf, after);
            ServiceResult? failure = (wasAmending, isAmending) switch
            {
                (false, true) => await recorder.OpenAsync(module, entry, reason, ct),
                // 從一個變更狀態直接轉到另一個：一筆單同時只能有一筆未結束變更（設計 §4.2 第 1 條），整筆回滾
                (true, true) when wf.StateOf(before) != wf.StateOf(after) => AmendMessages.AlreadyOpen(),
                (true, false) => await recorder.CloseAsync(module, entry, ct),
                _ => null,
            };
            if (failure is not null) return failure;
        }
        return null;
    }
}
