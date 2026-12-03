using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AmendService.Data;
using DynamicModules.Application.Dynamic.Display;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordHistory;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Amendments;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.AmendService.Queries.GetRecordAmendments;

/// <summary>
/// 變更紀錄清單（s2f 設計 §4.7）：讀取權照記錄（看不到 → 404）；差異裡讀者看不到的欄位整筆不出現，
/// 價格保護的欄位而讀者沒有價格權限時遮住（Masked、文字為 null），與歷程同一套欄位權限。
/// </summary>
public class GetRecordAmendmentsHandler(
    IModuleRepository modules, IRecordRepository records, IRecordAmendmentRepository amendments, IPermissionRepository permissions,
    IDynamicAccessGuard guard, ReferenceResolver resolver, PolicyService.CachedSystemPolicy policy, RequestLocale requestLocale,
    Common.Localization.IMessageCatalog messages)
    : IRequestHandler<GetRecordAmendmentsRequest, ServiceResult>
{
    private sealed record Source(Module Module, EffectivePermissions Perms);

    public async Task<ServiceResult> Handle(GetRecordAmendmentsRequest request, CancellationToken ct)
    {
        if (await RecordReadGate.ReadAsync(request.Id, records, modules, guard, ct) is not { } seen) return RecordReadGate.NotFound();
        var (record, module, p) = seen;
        var rows = await amendments.ListAsync(record.Id, ct);
        if (rows.Count == 0) return ServiceResult.Success(new List<RecordAmendmentResponse>());

        var sources = new Dictionary<string, Source> { [""] = new(module, p) };
        foreach (var child in await DetailWriter.ReadableDetailModulesAsync(modules, module, ct))
            if ((await guard.AuthorizeDetailAsync(module, child, PermissionAction.Read, ct)).Permissions is { } cp) sources[child.Key] = new(child, cp);
        var lc = requestLocale.For(request.Locale);
        var display = policy.Display(lc.Locale, messages);
        var userNames = (await permissions.ListUsersAsync(ct)).ToDictionary(u => u.UserId, u => u.DisplayName);
        var statusField = module.Workflow is { } wf ? module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId) : null;

        var result = new List<RecordAmendmentResponse>();
        foreach (var a in rows)
        {
            var closedTo = a.ClosedToOptionId is { } to && statusField?.Options.FirstOrDefault(o => o.Id == to) is { } option && p.CanSee(statusField)
                ? option.LabelI18n.Resolve(lc) : null;
            var diff = a.DiffJson is null ? null : await DiffAsync(AmendmentDiffData.Parse(a.DiffJson), sources, display, userNames, lc, ct);
            result.Add(new RecordAmendmentResponse(a.Seq, a.Reason, a.OpenedUserId, userNames.GetValueOrDefault(a.OpenedUserId, a.OpenedUserId), a.OpenedTime,
                a.ClosedUserId, a.ClosedUserId is { } cu ? userNames.GetValueOrDefault(cu, cu) : null, a.ClosedTime, closedTo, a.ClosedByCancel, diff));
        }
        return ServiceResult.Success(result);
    }

    private async Task<AmendmentDiffResponse> DiffAsync(
        AmendmentDiffData diff, Dictionary<string, Source> sources, FieldDisplayContext display, IReadOnlyDictionary<string, string> userNames,
        LocaleContext lc, CancellationToken ct)
    {
        var header = await FieldsAsync(sources[""], diff.Header, display, userNames, lc, ct);
        var lines = new List<AmendmentLineText>();
        foreach (var (moduleKey, d) in diff.Details)
        {
            if (!sources.TryGetValue(moduleKey, out var source)) continue;   // 讀者看不到的明細模組整組不出現
            var titleVisible = source.Module.TitleVisibleTo(source.Perms);
            async Task<string?> TitleAsync(long rowId) => titleVisible ? (await records.GetAsync(rowId, ct))?.Title : null;
            foreach (var r in d.Added) lines.Add(new AmendmentLineText(moduleKey, r.RowId, r.Seq, await TitleAsync(r.RowId), "added", []));
            foreach (var r in d.Removed) lines.Add(new AmendmentLineText(moduleKey, r.RowId, r.Seq, await TitleAsync(r.RowId), "removed", []));
            foreach (var r in d.Modified)
                if (await FieldsAsync(source, r.Fields, display, userNames, lc, ct) is { Count: > 0 } fields)
                    lines.Add(new AmendmentLineText(moduleKey, r.RowId, r.Seq, await TitleAsync(r.RowId), "modified", fields));
        }
        return new AmendmentDiffResponse(header, lines, diff.NotifyGroupsEmpty);
    }

    private async Task<List<AmendmentFieldText>> FieldsAsync(
        Source source, List<FieldChange> changes, FieldDisplayContext display, IReadOnlyDictionary<string, string> userNames, LocaleContext lc, CancellationToken ct)
    {
        var fields = source.Module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Key);
        var visible = new List<(FieldChange Change, Field Field)>();
        var result = new List<AmendmentFieldText>();
        foreach (var c in changes)
        {
            if (!fields.TryGetValue(c.Key, out var f)) continue;
            if (source.Perms.CanSee(f)) visible.Add((c, f));
            else if (PricingMasked(f, source.Perms)) result.Add(new AmendmentFieldText(f.Key, f.LabelI18n.Resolve(lc), null, null, true));
        }
        var refs = visible.Where(v => v.Field.Type == FieldType.Reference).ToList();
        var oldRefs = await HistoryValueText.ResolveReferencesAsync(resolver, source.Module, source.Perms, refs.Select((v, i) => ((long)i, v.Field, v.Change.Old?.GetRawText())), ct);
        var newRefs = await HistoryValueText.ResolveReferencesAsync(resolver, source.Module, source.Perms, refs.Select((v, i) => ((long)i, v.Field, v.Change.New?.GetRawText())), ct);
        foreach (var (c, f) in visible)
        {
            var i = refs.FindIndex(r => ReferenceEquals(r.Change, c));
            ReferenceInfo? Ref(Dictionary<long, Dictionary<string, ReferenceInfo>> d) => i < 0 ? null : d.GetValueOrDefault(i)?.GetValueOrDefault(f.Key);
            result.Add(new AmendmentFieldText(f.Key, f.LabelI18n.Resolve(lc),
                HistoryValueText.Text(f, c.Old, display, Ref(oldRefs), userNames), HistoryValueText.Text(f, c.New, display, Ref(newRefs), userNames), false));
        }
        return result.OrderBy(r => changes.FindIndex(c => c.Key == r.FieldKey)).ToList();
    }

    /// <summary>沒有價格權限而被隱藏的金額欄位（同 PermissionResolver 的價格遮罩：金額與以金額為結果的計算欄位）。</summary>
    private static bool PricingMasked(Field f, EffectivePermissions p) =>
        !p.Can(PermissionAction.Pricing) && (f.Type == FieldType.Currency || f.Type is FieldType.Rollup or FieldType.Formula && f.Config.ResultType == "currency");
}
