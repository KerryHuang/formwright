using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Lookups;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 被引用後鎖欄位（s2g1 C-04）。排在事件之後（Order 9）：事件效果直接呼叫 handler、不進寫入階段，放前面會看不到事件寫入與鏡像沖銷。
/// 這是資料完整性守衛，系統寫入同樣受限。自動轉移（Order 10 與管線外的整批重算）也不經過寫入階段，
/// 由 <see cref="WorkflowService.Auto.AutoTransitionExecutor"/> 寫完後以同一份 <see cref="EvaluateAsync"/> 檢查（s4p2 修正第一輪）。
/// </summary>
public sealed class ReferenceLockStage(
    IWriteJournal journal, IModuleRepository modules, IRecordRepository records, IAppRepository apps, IDynamicAccessGuard guard,
    LookupReader reader, ISystemIdentity system, ErrorAudience audience)
    : IWriteStage
{
    private IReadOnlyList<Module>? _all;

    public int Order => 9;

    public Task<ServiceResult?> RunAsync(CancellationToken ct) => EvaluateAsync(JournalView.Merge(journal.Entries), ct);

    /// <summary>對指定的（已合併）日誌項目檢查；寫入階段與自動轉移共用。</summary>
    public async Task<ServiceResult?> EvaluateAsync(IReadOnlyList<JournalEntry> merged, CancellationToken ct)
    {
        var loaded = new Dictionary<long, Module?>();
        foreach (var e in merged)
        {
            if (e.Kind != JournalKind.Modified || e.BeforeValues is null) continue;
            if (!e.BeforeDeleted && await UsedLookupRowAsync(e, ct) is { } used) return used;
            if (e.AfterDeleted) continue;
            if (!loaded.TryGetValue(e.ModuleId, out var module))
                loaded[e.ModuleId] = module = await modules.GetByIdAsync(e.ModuleId, includeChildren: true, ct);
            var declared = DeclaredOf(module);
            if (declared.Count == 0) continue;
            var before = RecordValueProcessor.Parse(e.BeforeValues);
            var after = RecordValueProcessor.Parse(e.AfterValues);
            foreach (var field in declared.Where(f => Raw(before, f.Key) != Raw(after, f.Key)))
            {
                // 只鎖值轉移（s4p2 K-03）：這次改動是列出的轉移才檢查，其他改動照常
                if (field.Config.LockWhenReferenced!.Transitions is { } transitions)
                {
                    if (LockedTransition(field, transitions, before, after) is not { } locked) continue;
                    if (await ReferencingAsync(module!, field, e.RecordId, ct) is not { } hit) continue;
                    var recordTitle = await TitleAsync(e.RecordId, ct);
                    var reading = audience.OfOperator(module!, e);
                    // 選項名稱就是欄位的值：看不到欄位時改用整欄鎖住的說法，錯誤代碼不變（#637）
                    if (!await reading.SeesAsync(field, ct))
                        return ServiceResult.Conflict(
                            MessageRef.Of(MessageText.FieldLockedByReference, recordTitle, await ModuleLabelAsync(hit.Module, ct), await reading.LabelAsync(field, ct)),
                            MessageText.TransitionLockedByReference);
                    var toLabel = (object?)field.Options.FirstOrDefault(o => o.Id == locked.To)?.LabelI18n ?? locked.To.ToString(CultureInfo.InvariantCulture);
                    return ServiceResult.Conflict(
                        MessageRef.Of(MessageText.TransitionLockedByReference, recordTitle, await ReferencingLabelAsync(hit.Module, hit.RecordId, ct), toLabel),
                        MessageText.TransitionLockedByReference);
                }
                if (await ReferencingModuleAsync(module!, field, e.RecordId, ct) is not { } referencing) continue;
                var title = await TitleAsync(e.RecordId, ct);
                return ServiceResult.Conflict(
                    MessageRef.Of(MessageText.FieldLockedByReference, title, await ModuleLabelAsync(referencing, ct), await audience.OfOperator(module!, e).LabelAsync(field, ct)),
                    MessageText.FieldLockedByReference);
            }
        }
        return null;
    }

    /// <summary>
    /// 用過的查表列（s2g1 C-01）：某個欄位拿這個模組當查表來源，而且有記錄的值正好對得上這一列時，這列不能刪、
    /// 對應欄位不能改。停用（改其他欄位）不擋。$self 與排除模式不算「使用」，由寫入時的候選檢查把關。
    /// </summary>
    private async Task<ServiceResult?> UsedLookupRowAsync(JournalEntry e, CancellationToken ct)
    {
        _all ??= await modules.ListWithFieldsAsync(ct);
        var before = RecordValueProcessor.Parse(e.BeforeValues!);
        var after = e.AfterDeleted ? null : RecordValueProcessor.Parse(e.AfterValues);
        foreach (var host in _all)
        foreach (var field in host.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active))
        {
            if (field.Config.Lookup is not { Except: false } lookup || lookup.ModuleId != e.ModuleId
                || lookup.Match.Any(m => m.EqSpecial is not null)) continue;
            // 查表列欄位 → 使用它的欄位
            var pairs = lookup.Match.Where(m => m.EqFieldId is not null).Select(m => (Row: m.FieldId, Host: m.EqFieldId!.Value, m.EqParent)).ToList();
            if (lookup.CandidateFieldId is { } candidate) pairs.Add((candidate, field.Id, false));
            if (pairs.Count == 0) continue;
            long? changed = after is null
                ? null
                : pairs.Select(x => x.Row).FirstOrDefault(id => Raw(before, LookupReader.KeyOfField(id)) != Raw(after, LookupReader.KeyOfField(id)));
            if (after is not null && changed is null or 0) continue;
            if (!await UsedAsync(host, pairs, before, ct)) continue;
            var title = await TitleAsync(e.RecordId, ct);
            if (after is null)
                return ServiceResult.Conflict(
                    MessageRef.Of(MessageText.LookupRowInUse, title, await ModuleLabelAsync(host, ct)), MessageText.LookupRowInUse);
            var source = await modules.GetByIdAsync(e.ModuleId, includeChildren: true, ct);
            var label = await audience.OfOperator(source!, e).LabelAsync(source!.Blocks.SelectMany(b => b.Fields).First(f => f.Id == changed), ct);
            return ServiceResult.Conflict(
                MessageRef.Of(MessageText.FieldLockedByReference, title, await ModuleLabelAsync(host, ct), label),
                MessageText.FieldLockedByReference);
        }
        return null;
    }

    private async Task<bool> UsedAsync(
        Module host, List<(long Row, long Host, bool EqParent)> pairs, IReadOnlyDictionary<string, JsonElement?> row, CancellationToken ct)
    {
        var own = new List<(long, string)>();
        var onParent = new List<(long Field, string Value)>();
        foreach (var pair in pairs)
        {
            // 查表列的值空白就沒有記錄會用到它
            if (LookupMatch.KeyOf(row.GetValueOrDefault(LookupReader.KeyOfField(pair.Row))) is not { } value) return false;
            if (pair.EqParent) onParent.Add((pair.Host, value));
            else own.Add((pair.Host, value));
        }
        var found = await reader.RowsAsync(host, own, ct);
        if (onParent.Count == 0) return found.Count > 0;
        var parentField = ModuleRelations.DetailFieldOf(host);
        foreach (var (_, values) in found)
        {
            if (parentField is null
                || !long.TryParse(LookupMatch.KeyOf(values.GetValueOrDefault(parentField.Key)), out var parentId)
                || await records.GetAsync(parentId, ct) is not { DeleteFlag: false } parent) continue;
            var header = RecordValueProcessor.Parse(parent.ValuesJson);
            if (onParent.All(c => LookupMatch.KeyOf(header.GetValueOrDefault(LookupReader.KeyOfField(c.Field))) == c.Value)) return true;
        }
        return false;
    }

    /// <summary>這筆記錄目前不能改的欄位 Id（記錄頁的唯讀提示）。只鎖值轉移的欄位不算整欄唯讀（K-03）。</summary>
    public async Task<IReadOnlySet<long>> LockedFieldsAsync(Module module, long recordId, CancellationToken ct)
    {
        var locked = new HashSet<long>();
        foreach (var field in DeclaredOf(module).Where(f => f.Config.LockWhenReferenced!.Transitions is null))
            if (await ReferencingModuleAsync(module, field, recordId, ct) is not null) locked.Add(field.Id);
        return locked;
    }

    /// <summary>這次改動符合的被鎖轉移（下拉欄位：前後兩個值都是單一選項）；不是列出的轉移回 null。</summary>
    private static LockTransition? LockedTransition(
        Field field, List<LockTransition> transitions, IReadOnlyDictionary<string, JsonElement?> before, IReadOnlyDictionary<string, JsonElement?> after)
    {
        static long? Option(IReadOnlyDictionary<string, JsonElement?> values, string key) =>
            values.TryGetValue(key, out var v) && v is { ValueKind: JsonValueKind.String } s && s.GetString() is { } text
            && text.StartsWith("opt_", StringComparison.Ordinal)
            && long.TryParse(text.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
        var from = Option(before, field.Key);
        var to = Option(after, field.Key);
        return from is null || to is null ? null : transitions.FirstOrDefault(t => t.From == from && t.To == to);
    }

    /// <summary>引用這筆記錄的第一筆記錄（依 Id）與它的模組；同 <see cref="ReferencingModuleAsync"/> 的判定。</summary>
    private async Task<(Module Module, long RecordId)?> ReferencingAsync(Module module, Field field, long recordId, CancellationToken ct)
    {
        var lockConfig = field.Config.LockWhenReferenced!;
        var refKey = recordId.ToString(CultureInfo.InvariantCulture);
        var candidates = new List<(long FieldId, Module Source)>();
        if (lockConfig.Any)
            candidates.AddRange((await modules.ListIncomingReferenceFieldsAsync(module.Key, ct))
                .Where(x => x.Field.Config.Relation != ReferenceRelation.Detail).Select(x => (x.Field.Id, x.Source)));
        else
            foreach (var item in lockConfig.Fields ?? [])
            {
                if (await apps.GetByKeyAsync(item.App, ct) is not { } app) continue;
                if (!(await apps.GetBindingsAsync(app.Id, ct)).Fields.TryGetValue(item.Field, out var fieldId)) continue;
                if (await modules.GetByFieldIdAsync(fieldId, ct) is { } source) candidates.Add((fieldId, source));
            }
        foreach (var (fieldId, source) in candidates)
        {
            var first = (await records.ListByRefAsync(fieldId, refKey, ct))
                .Where(r => !r.DeleteFlag && (source.Id != module.Id || r.Id != recordId)).OrderBy(r => r.Id).FirstOrDefault();
            if (first is not null) return (source, first.Id);
        }
        return null;
    }

    /// <summary>引用者的說明：操作者讀得到那筆記錄時是「模組名稱 標題」，否則是不透露內容的「其他記錄」（#280）。</summary>
    private async Task<object> ReferencingLabelAsync(Module referencing, long recordId, CancellationToken ct)
    {
        if (await ModuleLabelAsync(referencing, ct) is not I18nText name || await reader.VisibleTitleAsync(recordId, ct) is not { Length: > 0 } title)
            return MessageRef.Of(MessageText.ReferenceOtherRecords);
        return MessageRef.Of(MessageText.TraceListItemNoState, name, title);
    }

    private static List<Field> DeclaredOf(Module? module) =>
        module?.Blocks.SelectMany(b => b.Fields).Where(f => f.Config.LockWhenReferenced is not null).ToList() ?? [];

    private static string Raw(IReadOnlyDictionary<string, JsonElement?> values, string key) =>
        values.TryGetValue(key, out var v) && v is { ValueKind: not JsonValueKind.Null } e ? e.GetRawText() : "";

    /// <summary>引用這筆記錄、讓欄位鎖住的模組；沒有回 null。夥伴應用程式沒開就沒有它的代號對照，該項略過。</summary>
    private async Task<Module?> ReferencingModuleAsync(Module module, Field field, long recordId, CancellationToken ct)
    {
        var lockConfig = field.Config.LockWhenReferenced!;
        var refKey = recordId.ToString(CultureInfo.InvariantCulture);
        if (lockConfig.Any)
        {
            foreach (var (source, reference) in await modules.ListIncomingReferenceFieldsAsync(module.Key, ct))
                if (reference.Config.Relation != ReferenceRelation.Detail && await AnyAsync(reference.Id, source.Id, ct)) return source;
            return null;
        }
        foreach (var item in lockConfig.Fields ?? [])
        {
            if (await apps.GetByKeyAsync(item.App, ct) is not { } app) continue;
            if (!(await apps.GetBindingsAsync(app.Id, ct)).Fields.TryGetValue(item.Field, out var fieldId)) continue;
            if (await modules.GetByFieldIdAsync(fieldId, ct) is { } source && await AnyAsync(fieldId, source.Id, ct)) return source;
        }
        return null;

        // 記錄指向自己不算「被引用」
        async Task<bool> AnyAsync(long fieldId, long sourceModuleId, CancellationToken token) =>
            (await records.ListByRefAsync(fieldId, refKey, token)).Any(r => sourceModuleId != module.Id || r.Id != recordId);
    }

    /// <summary>操作者讀得到那筆記錄的標題才帶標題（#280），否則用 Id。</summary>
    private async Task<string> TitleAsync(long recordId, CancellationToken ct) =>
        await reader.VisibleTitleAsync(recordId, ct) is { Length: > 0 } title ? title : recordId.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// 讀者對引用模組沒有讀取權時不透露模組名稱。系統身分下的寫入（外部資料來源等）也照原操作者判斷（#280）：
    /// 訊息會存成略過原因或回給操作者；身分不是使用者時查不到權限，一律不透露。只影響訊息，不影響鎖定判斷。
    /// </summary>
    private async Task<object> ModuleLabelAsync(Module referencing, CancellationToken ct)
    {
        using var asOperator = system.Suspend();
        var module = (await modules.GetByIdAsync(referencing.Id, includeChildren: true, ct))!;
        var parentKey = ModuleRelations.DetailFieldOf(module)?.Config.RefTarget?.Key;
        var access = parentKey is not null && await modules.GetByKeyAsync(parentKey, includeChildren: true, ct) is { } parent
            ? await guard.AuthorizeDetailAsync(parent, module, PermissionAction.Read, ct)
            : await guard.AuthorizeAsync(module, PermissionAction.Read, ct);
        return access.Permissions is null ? MessageRef.Of(MessageText.ReferenceOtherRecords) : module.NameI18n;
    }
}
