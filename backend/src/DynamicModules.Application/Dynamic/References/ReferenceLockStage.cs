using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 被引用後鎖欄位（s2g1 C-04）。排在事件之後（Order 9）：事件效果直接呼叫 handler、不進寫入階段，放前面會看不到事件寫入與鏡像沖銷。
/// 這是資料完整性守衛，系統寫入同樣受限。
/// </summary>
public sealed class ReferenceLockStage(
    IWriteJournal journal, IModuleRepository modules, IRecordRepository records, IAppRepository apps, IDynamicAccessGuard guard)
    : IWriteStage
{
    public int Order => 9;

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var loaded = new Dictionary<long, Module?>();
        foreach (var e in JournalView.Merge(journal.Entries))
        {
            if (e.Kind != JournalKind.Modified || e.AfterDeleted || e.BeforeValues is null) continue;
            if (!loaded.TryGetValue(e.ModuleId, out var module))
                loaded[e.ModuleId] = module = await modules.GetByIdAsync(e.ModuleId, includeChildren: true, ct);
            var declared = DeclaredOf(module);
            if (declared.Count == 0) continue;
            var before = RecordValueProcessor.Parse(e.BeforeValues);
            var after = RecordValueProcessor.Parse(e.AfterValues);
            foreach (var field in declared.Where(f => Raw(before, f.Key) != Raw(after, f.Key)))
            {
                if (await ReferencingModuleAsync(module!, field, e.RecordId, ct) is not { } referencing) continue;
                var title = (await records.GetAsync(e.RecordId, ct))?.Title ?? e.RecordId.ToString(CultureInfo.InvariantCulture);
                return ServiceResult.Conflict(
                    MessageRef.Of(MessageText.FieldLockedByReference, title, await ModuleLabelAsync(referencing, ct), field.LabelI18n),
                    MessageText.FieldLockedByReference);
            }
        }
        return null;
    }

    /// <summary>這筆記錄目前不能改的欄位 Id（記錄頁的唯讀提示）。</summary>
    public async Task<IReadOnlySet<long>> LockedFieldsAsync(Module module, long recordId, CancellationToken ct)
    {
        var locked = new HashSet<long>();
        foreach (var field in DeclaredOf(module))
            if (await ReferencingModuleAsync(module, field, recordId, ct) is not null) locked.Add(field.Id);
        return locked;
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

    /// <summary>讀者對引用模組沒有讀取權時不透露模組名稱。</summary>
    private async Task<object> ModuleLabelAsync(Module referencing, CancellationToken ct)
    {
        var module = (await modules.GetByIdAsync(referencing.Id, includeChildren: true, ct))!;
        var parentKey = ModuleRelations.DetailFieldOf(module)?.Config.RefTarget?.Key;
        var access = parentKey is not null && await modules.GetByKeyAsync(parentKey, includeChildren: true, ct) is { } parent
            ? await guard.AuthorizeDetailAsync(parent, module, PermissionAction.Read, ct)
            : await guard.AuthorizeAsync(module, PermissionAction.Read, ct);
        return access.Permissions is null ? MessageRef.Of(MessageText.ReferenceOtherRecords) : module.NameI18n;
    }
}
