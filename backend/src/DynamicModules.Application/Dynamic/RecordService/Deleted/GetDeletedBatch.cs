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
        var record = ToResponse(access.Root, access.Module, members, rows, await ReferencesAsync(rows.Values, ct));
        var title = rows.GetValueOrDefault(access.Root.Id).Seen?.Title;
        var response = new DeletedBatchPreview(await presenter.ToResponseAsync(access.Batch, title, await presenter.UserNamesAsync(ct), ct), record);
        return await ChangedAsync(access.Batch, members, ct) ?? ServiceResult.Success(response);
    }

    /// <summary>
    /// 值是分好幾次查詢讀的：中途批次被清除、還原或沖銷，組出來的就不完整，回 409（#597）。比的是批次版本與成員編號，
    /// 不能比讀到幾筆——看不到的明細本來就不在回應裡。沒變回 null。
    /// </summary>
    private async Task<ServiceResult?> ChangedAsync(RecordDeleteBatch read, IReadOnlyList<Record> members, CancellationToken ct)
    {
        var (batch, ids) = await batches.ReadCurrentAsync(read.Id, ct);
        if (batch is null) return DeletedRecordGate.Blocked(MessageText.RestoreIncomplete);
        if (await batchGate.RejectClosedAsync(batch, ct) is { } closed) return closed;
        return batch.RowVersion != read.RowVersion || !ids.SequenceEqual(members.Select(m => m.Id)) ? DeletedRecordGate.Blocked(MessageText.RestoreIncomplete) : null;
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

    private static DynamicRecordResponse ToResponse(
        Record record, Module module, IReadOnlyList<Record> members, Dictionary<long, (Module Module, VisibleRecord Seen)> rows,
        IReadOnlyDictionary<(ReferenceTarget Target, string Key), ReferenceInfo> references)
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
                lines.Add(ToResponse(line, child, members, rows, references));
            if (lines.Count > 0) details[child.Key] = lines;
        }
        return new DynamicRecordResponse(record.Id, module.Key, seen?.Title ?? "",
            seen?.VisibleValues.ToDictionary(kv => kv.Key, kv => kv.Value) ?? [], record.OwnerUserId, record.CreatedUserId, record.CreatedTime,
            record.ModifiedUserId ?? record.CreatedUserId, record.ModifiedTime ?? record.CreatedTime, record.RowVersion,
            seen is null ? [] : ReferencesOf(module, seen).ToDictionary(r => r.Field.Key, r => references[(r.Target, r.Key)]), record.HostKey, details);
    }

    /// <summary>這筆看得到的參照值：欄位、目標與鍵。</summary>
    private static IEnumerable<(Field Field, ReferenceTarget Target, string Key)> ReferencesOf(Module module, VisibleRecord seen) =>
        from field in module.Blocks.SelectMany(b => b.Fields)
        where field is { Type: FieldType.Reference, Config.RefTarget: not null }
        let key = seen.VisibleValues.GetValueOrDefault(field.Key) is { ValueKind: not JsonValueKind.Null } value ? ReferenceHandler.KeyOf(value) : null
        where key is not null
        select (field, field.Config.RefTarget!, key);

    /// <summary>
    /// 參照顯示的標題與狀態，規則同 <see cref="ReferenceResolver"/>：看不到的不帶標題。全部列的參照收齊，同一個目標一次查回（#594）。
    /// </summary>
    private async Task<IReadOnlyDictionary<(ReferenceTarget Target, string Key), ReferenceInfo>> ReferencesAsync(
        IEnumerable<(Module Module, VisibleRecord Seen)> rows, CancellationToken ct)
    {
        var result = new Dictionary<(ReferenceTarget, string), ReferenceInfo>();
        foreach (var group in rows.SelectMany(r => ReferencesOf(r.Module, r.Seen)).GroupBy(r => r.Target, r => r.Key))
        {
            var keys = group.Distinct().ToList();
            var info = group.Key.Kind == ReferenceTarget.EntityKind ? await EntitiesAsync(group.Key.Key, keys, ct) : await RecordsAsync(group.Key.Key, keys, ct);
            foreach (var key in keys) result[(group.Key, key)] = info(key);
        }
        return result;
    }

    private async Task<Func<string, ReferenceInfo>> EntitiesAsync(string entityKey, IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var titles = providers.Get(entityKey) is { } provider ? await provider.TitlesAsync(keys, ct) : new Dictionary<string, string>();
        return key => titles.TryGetValue(key, out var title) ? new ReferenceInfo(key, title, ReferenceInfo.Ok) : new ReferenceInfo(key, null, ReferenceInfo.Missing);
    }

    private async Task<Func<string, ReferenceInfo>> RecordsAsync(string moduleKey, IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        static long? Parse(string key) => long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
        var view = await modules.GetByKeyAsync(moduleKey, includeChildren: true, ct) is { } target && await gate.OpenAsync(target, ct) is { TitleVisible: true } open ? open : null;
        var found = view is null ? null : await view.ByIdsAsync(keys.Select(Parse).OfType<long>().ToList(), ct);
        return key => Parse(key) is not { } id ? new ReferenceInfo(key, null, ReferenceInfo.Missing)
            : found is null ? new ReferenceInfo(key, null, ReferenceInfo.Restricted)
            : found[id] switch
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
