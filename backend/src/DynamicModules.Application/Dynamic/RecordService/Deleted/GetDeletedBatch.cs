using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Deleted;

/// <summary>還原前的唯讀預覽（階段 5 設計 §8.2）：欄位與標題照讀取權限；已還原、已沖銷、過保留期的批次和還原回同樣的原因。</summary>
public sealed record GetDeletedBatchRequest(long Id) : IRequest<ServiceResult>;

public sealed record DeletedBatchPreview(DeletedBatchResponse Batch, DynamicRecordResponse Record);

public sealed class GetDeletedBatchHandler(
    DeletedRecordGate batchGate, IRecordDeleteBatchRepository batches, IModuleRepository modules, IRecordGate gate,
    ReferenceProviderRegistry providers, DeletedBatchPresenter presenter) : IRequestHandler<GetDeletedBatchRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetDeletedBatchRequest request, CancellationToken ct)
    {
        var (access, failure) = await batchGate.OpenAsync(request.Id, ct);
        if (access is null) return failure!;
        if (await batchGate.RejectClosedAsync(access.Batch, ct) is { } closed) return closed;

        var members = await batches.ListMembersAsync(access.Batch.Id, ct);
        // 有成員已永久清除（清除可能就在這兩次查詢之間提交）：列出來會像完整的一批，和還原回同樣的原因（#597）
        if (members.Count != access.Batch.MemberCount) return DeletedRecordGate.Blocked(MessageText.RestoreIncomplete);
        var rows = await SeenAsync(members, ct);
        var record = await ToResponseAsync(access.Root, access.Module, members, rows, ct);
        var title = rows.GetValueOrDefault(access.Root.Id).Seen?.Title;
        return ServiceResult.Success(new DeletedBatchPreview(
            await presenter.ToResponseAsync(access.Batch, title, await presenter.UserNamesAsync(ct), ct), record));
    }

    /// <summary>批次成員裡讀者看得到的值；每個模組一次查詢。</summary>
    private async Task<Dictionary<long, (Module Module, VisibleRecord Seen)>> SeenAsync(IReadOnlyList<Record> members, CancellationToken ct)
    {
        var result = new Dictionary<long, (Module, VisibleRecord)>();
        foreach (var group in members.GroupBy(m => m.ModuleId))
            if (await modules.GetByIdAsync(group.Key, includeChildren: true, ct) is { } module && await gate.OpenAsync(module, ct) is { } view)
                foreach (var (id, seen) in await view.ByIdsWithDeletedAsync(group.Select(m => m.Id).ToList(), ct)) result[id] = (module, seen);
        return result;
    }

    private async Task<DynamicRecordResponse> ToResponseAsync(
        Record record, Module module, IReadOnlyList<Record> members, Dictionary<long, (Module Module, VisibleRecord Seen)> rows, CancellationToken ct)
    {
        var seen = rows.GetValueOrDefault(record.Id).Seen;
        var details = new Dictionary<string, IReadOnlyList<DynamicRecordResponse>>();
        foreach (var group in members.Where(m => rows.ContainsKey(m.Id)).GroupBy(m => rows[m.Id].Module.Key))
        {
            var child = rows[group.First().Id].Module;
            if (ModuleRelations.DetailFieldOf(child) is not { } parentField || parentField.Config.RefTarget?.Key != module.Key) continue;
            var lines = new List<DynamicRecordResponse>();
            // 掛在哪張表頭是結構不是資料，用成員自己的值判斷；要給人看的值仍只取看得到的
            foreach (var line in group.Where(m => IdOf(RecordValueProcessor.Parse(m.ValuesJson).GetValueOrDefault(parentField.Key)) == record.Id))
                lines.Add(await ToResponseAsync(line, child, members, rows, ct));
            if (lines.Count > 0) details[child.Key] = lines;
        }
        return new DynamicRecordResponse(record.Id, module.Key, seen?.Title ?? "",
            seen?.VisibleValues.ToDictionary(kv => kv.Key, kv => kv.Value) ?? [], record.OwnerUserId, record.CreatedUserId, record.CreatedTime,
            record.ModifiedUserId ?? record.CreatedUserId, record.ModifiedTime ?? record.CreatedTime, record.RowVersion,
            seen is null ? new Dictionary<string, ReferenceInfo>() : await ReferencesAsync(module, seen, ct), record.HostKey, details);
    }

    /// <summary>參照顯示的標題與狀態，規則同 <see cref="ReferenceResolver"/>：看不到的不帶標題。</summary>
    private async Task<IReadOnlyDictionary<string, ReferenceInfo>> ReferencesAsync(Module module, VisibleRecord seen, CancellationToken ct)
    {
        var result = new Dictionary<string, ReferenceInfo>();
        foreach (var field in module.Blocks.SelectMany(b => b.Fields).Where(f => f is { Type: FieldType.Reference, Config.RefTarget: not null }))
        {
            if (seen.VisibleValues.GetValueOrDefault(field.Key) is not { ValueKind: not JsonValueKind.Null } value
                || ReferenceHandler.KeyOf(value) is not { } key) continue;
            result[field.Key] = field.Config.RefTarget!.Kind == ReferenceTarget.EntityKind
                ? await EntityAsync(field.Config.RefTarget.Key, key, ct) : await RecordAsync(field.Config.RefTarget.Key, key, ct);
        }
        return result;
    }

    private async Task<ReferenceInfo> EntityAsync(string entityKey, string key, CancellationToken ct) =>
        providers.Get(entityKey) is { } provider && (await provider.TitlesAsync([key], ct)).TryGetValue(key, out var title)
            ? new ReferenceInfo(key, title, ReferenceInfo.Ok) : new ReferenceInfo(key, null, ReferenceInfo.Missing);

    private async Task<ReferenceInfo> RecordAsync(string moduleKey, string key, CancellationToken ct)
    {
        if (!long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return new ReferenceInfo(key, null, ReferenceInfo.Missing);
        if (await modules.GetByKeyAsync(moduleKey, includeChildren: true, ct) is not { } target || await gate.OpenAsync(target, ct) is not { TitleVisible: true } view)
            return new ReferenceInfo(key, null, ReferenceInfo.Restricted);
        return (await view.ByIdsAsync([id], ct))[id] switch
        {
            { State: LookupState.Visible, Record: { } row } => new ReferenceInfo(key, row.Title, ReferenceInfo.Ok),
            { State: LookupState.Restricted } => new ReferenceInfo(key, null, ReferenceInfo.Restricted),
            _ => new ReferenceInfo(key, null, ReferenceInfo.Missing),
        };
    }

    internal static long? IdOf(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Number or JsonValueKind.String } v
        && long.TryParse(ReferenceHandler.KeyOf(v), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
}
