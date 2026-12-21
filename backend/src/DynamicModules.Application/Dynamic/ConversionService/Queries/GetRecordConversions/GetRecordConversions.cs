using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ConversionService.Queries.GetRecordConversions;

public record GetRecordConversionsRequest(long RecordId) : IRequest<ServiceResult>;

/// <summary>這張來源記錄可以做的轉換（只列啟用中的定義）、每個來源明細列的已轉量與剩餘量，以及已轉出的目標單據。</summary>
public class GetRecordConversionsHandler(
    IConversionRepository conversions, IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, ConversionLedger ledger,
    ConversionValidator validator, ConversionLineFilter filter, IntegrationConversionGate integrationGate,
    TraceService.FulfillsOffset fulfills, ConversionGrouper grouper, Common.Localization.IMessageCatalog messages, RequestLocale locale)
    : IRequestHandler<GetRecordConversionsRequest, ServiceResult>
{
    public const string TargetAddDenied = "沒有目標模組的新增權限";
    public const string QuantityHidden = "沒有數量欄位的檢視權限";

    public async Task<ServiceResult> Handle(GetRecordConversionsRequest request, CancellationToken ct)
    {
        // 看不到這筆就和不存在相同（#15）
        if (await RecordReadGate.ReadAsync(request.RecordId, records, modules, guard, ct) is not { } seen) return RecordReadGate.NotFound();
        var (record, source, perms) = seen;

        var sourceValues = RecordValueProcessor.Parse(record.ValuesJson);
        var result = new List<ConversionAvailability>();
        foreach (var conversion in (await conversions.ListBySourceAsync(source.Id, ct)).Where(c => c.Active))
        {
            // 整合轉換在整合沒有運作時不列（TD-02）
            if (!await integrationGate.IsUsableAsync(conversion, ct)) continue;
            var target = await modules.GetByIdAsync(conversion.TargetModuleId, includeChildren: true, ct);
            if (!target.IsReadable()) continue;

            string? reason = source.IsWritable() && target.IsWritable() ? null : ModuleGate.ClosedMessage;
            var def = conversion.Definition;
            // 定義已失效（追溯欄位被停用、被帶值佔用…）：不能轉，也不去算剩餘量（欄位可能已不在）
            var valid = await validator.IsDefinitionValidAsync(source, target, def, ct);
            if (reason is null && !valid) reason = Commands.ConvertRecord.ConvertRecordHandler.DefinitionInvalid;
            if (reason is null && def.SourceStates.Count > 0 && (source.Workflow?.StateOf(sourceValues) is not { } state || !def.SourceStates.Contains(state)))
                reason = Commands.ConvertRecord.ConvertRecordHandler.SourceStateMessage;
            var add = await guard.AuthorizeAsync(target, PermissionAction.Add, ct);
            if (reason is null && add.Permissions is null) reason = TargetAddDenied;

            List<ConversionLineStatus>? lines = null;
            string? groupFields = null;
            if (def.Lines is { } cfg && valid)
            {
                (lines, var hidden, groupFields, var hiddenMessage) = await LinesAsync(conversion, source, target, record, ct);
                if (reason is null && hidden) reason = QuantityHidden;
                // 容許比例、分組欄位、表頭取自明細的來源欄位或明細條件欄位看不到（K-01、#525）：轉換會 403，這裡先說明、不列明細
                if (reason is null && hiddenMessage is not null) reason = messages.Get(locale.Current, hiddenMessage);
            }
            else if (def.Lines is null && reason is null && (await ledger.ActiveTargetsOfAsync(conversion, target, record.Id, ct)).Count > 0)
                reason = Commands.ConvertRecord.ConvertRecordHandler.AlreadyConverted;

            var targetRead = await guard.AuthorizeAsync(target, PermissionAction.Read, ct);
            var targets = new List<ConvertedTarget>();
            if (targetRead.Permissions is { } tp)
            {
                var found = await ledger.ActiveTargetsOfAsync(conversion, target, record.Id, ct);
                var visible = await records.ListVisibleIdsAsync(target.Id, found.Select(t => t.Id).ToList(), tp.Records, ct, includeDeleted: true);
                foreach (var t in found.Where(t => visible.Contains(t.Id)))
                    targets.Add(new ConvertedTarget(t.Id, target.TitleVisibleTo(tp) ? t.Title : "", target.Key));
            }

            result.Add(new ConversionAvailability(conversion.Key, conversion.NameI18n, target.Key, target.NameI18n,
                reason is null, reason, lines, targets, def.Lines?.TolerancePercent ?? 0) { GroupFields = groupFields });
        }
        return ServiceResult.Success(result);
    }

    private async Task<(List<ConversionLineStatus>? Lines, bool Hidden, string? GroupFields, string? HiddenMessage)> LinesAsync(
        Conversion conversion, Module source, Module target, Record sourceRecord, CancellationToken ct)
    {
        var cfg = conversion.Definition.Lines!;
        var sourceLine = await modules.GetByKeyAsync(cfg.SourceModuleKey, includeChildren: true, ct);
        var targetLine = await modules.GetByKeyAsync(cfg.TargetModuleKey, includeChildren: true, ct);
        if (!sourceLine.IsReadable() || !targetLine.IsReadable()) return (null, false, null, null);
        var access = await guard.AuthorizeDetailAsync(source, sourceLine, PermissionAction.Read, ct);
        var qtyField = sourceLine.Blocks.SelectMany(b => b.Fields).First(f => f.Id == cfg.Quantity.From);
        if (access.Permissions is not { } p || !p.CanSee(qtyField)) return (null, true, null, null);
        // 明細容許比例欄位看不到（#525）：逐列比例與上限都由它算出，同數量欄位看不到，不列明細
        if (!TolerancePercent.VisibleTo(qtyField, sourceLine, p)) return (null, false, null, MessageText.ConversionToleranceHidden);
        // 分組（K-08）：讀者看得到分組欄位才算每列的分組值，前端只照這裡的結果預覽
        ConversionGrouper.Access? group = null;
        if (cfg.GroupBy is { Count: > 0 })
        {
            group = await grouper.AccessAsync(cfg, sourceLine, p, ct);
            if (group is null) return (null, false, null, MessageText.ConversionGroupHidden);
        }
        var sourceFields = sourceLine.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        if ((cfg.HeaderFromLines ?? []).Any(a => !sourceFields.TryGetValue(a.From, out var from) || !p.CanSee(from)))
            return (null, false, null, MessageText.ConversionAggregateHidden);
        // 明細條件依賴的欄位看不到（#525）：依它篩列會透露隱藏值，同分組欄位看不到
        if (await filter.ReaderAccessAsync(cfg, sourceLine, p, ct) is not { } whereView) return (null, false, null, MessageText.ConversionWhereHidden);

        var parentField = ModuleRelations.DetailFieldOf(sourceLine)!;
        var rows = (await records.ListByRefAsync(parentField.Id, sourceRecord.Id.ToString(), ct)).OrderBy(r => r.Id);
        // fulfills（s2e §4.5）：佔量多算履約欄位的基準量與其他來源；依賴失效時不列明細（fail closed，送出時回 409）
        var (converted, broken) = await ConversionRemaining.ConvertedAsync(ledger, fulfills, conversion, target, targetLine, sourceRecord.Id, rows.Select(r => r.Id).ToList(), ct);
        if (broken is not null) return (null, true, null, null);
        var list = new List<ConversionLineStatus>();
        foreach (var row in rows)
        {
            var values = RecordValueProcessor.Parse(row.ValuesJson);
            // 明細條件（D-09～D-13）：不符合的列不列、不計未轉量；已轉過後來不符合的列照樣不列（已轉量照算在帳本裡）
            // s3c K-11 含 anyOf；via 指向的記錄不在讀者資料範圍（null）也不列，不論符不符合（#525）
            if (await filter.ReaderMatchesAsync(cfg, sourceLine, whereView, values, ct) is not true) continue;
            var qty = ConversionLedger.NumberOf(values, qtyField.Key) ?? 0;
            var done = converted.GetValueOrDefault(row.Id);
            var percent = TolerancePercent.Of(qtyField, values, cfg.TolerancePercent) ?? 0;
            var max = Math.Max(0, ConversionRemaining.Limit(qtyField, values, cfg) - done);
            var title = sourceLine.TitleVisibleTo(p) ? row.Title : "";
            ConversionLineGroup? lineGroup = null;
            if (group is not null)
            {
                var g = await grouper.ValueAsync(group, row.Id, values, ct);
                lineGroup = g.Hidden ? new ConversionLineGroup(null, "", true)
                    : g.Key is null ? new ConversionLineGroup(null, "")
                    : new ConversionLineGroup(g.Key, group.Row ? title : await grouper.LabelAsync(group, g, ct));
            }
            list.Add(new ConversionLineStatus(row.Id, title, qty, done, qty - done, max, percent) { Group = lineGroup });
        }
        return (list, false, group is null ? null : grouper.FieldNames(group), null);
    }
}
