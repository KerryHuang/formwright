using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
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
    TraceService.FulfillsOffset fulfills, ConversionGrouper grouper, Common.Localization.IMessageCatalog messages, RequestLocale locale, IRecordGate gate)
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
            var add = await guard.AuthorizeAsync(target, PermissionAction.Add, ct);
            if (reason is null && add.Permissions is null) reason = TargetAddDenied;
            var stateAllows = Commands.ConvertRecord.ConvertRecordHandler.SourceStateAllows(def, source, sourceValues);
            if (reason is null && !stateAllows && Commands.ConvertRecord.ConvertRecordHandler.SourceStateVisible(source, perms))
                reason = Commands.ConvertRecord.ConvertRecordHandler.SourceStateMessage;

            List<ConversionLineStatus>? lines = null;
            string? groupFields = null;
            var sourceLine = def.Lines is { } from ? await modules.GetByKeyAsync(from.SourceModuleKey, includeChildren: true, ct) : null;
            var linePerms = sourceLine.IsReadable() ? (await guard.AuthorizeDetailAsync(source, sourceLine, PermissionAction.Read, ct)).Permissions : null;
            // 比例看不看得到和列不列得出明細無關：其他欄位也看不到、定義已失效而不列明細時，照樣不輸出比例
            var toleranceHidden = def.Lines is not null && ToleranceHidden(def.Lines, sourceLine, linePerms);
            if (def.Lines is not null && valid)
            {
                var found = await LinesAsync(conversion, source, target, record, sourceLine, linePerms, toleranceHidden, ct);
                // 判斷完表頭之後單據被移出讀者的範圍：和看不到記錄相同（#547）
                if (found.Outside) return RecordReadGate.NotFound();
                (lines, groupFields) = (found.Lines, found.GroupFields);
                if (reason is null && found.Hidden) reason = QuantityHidden;
                // 分組欄位、表頭取自明細的來源欄位或明細條件欄位看不到（K-01、#525）：轉換會 403，這裡先說明、不列明細
                if (reason is null && found.HiddenMessage is not null) reason = messages.Get(locale.Current, found.HiddenMessage);
            }
            else if (def.Lines is null && reason is null && (await ledger.ActiveTargetsOfAsync(conversion, target, record.Id, ct)).Count > 0)
                reason = Commands.ConvertRecord.ConvertRecordHandler.AlreadyConverted;

            // 狀態看不到（vg1 設計 §7.6）：放在和狀態無關的原因之後，句子不提狀態
            if (reason is null && !stateAllows) reason = messages.Get(locale.Current, MessageText.ConversionUnavailable);

            var targetRead = await guard.AuthorizeAsync(target, PermissionAction.Read, ct);
            var targets = new List<ConvertedTarget>();
            if (targetRead.Permissions is { } tp)
            {
                // 範圍判斷與取值同一次查詢（#538）
                foreach (var t in await ledger.VisibleActiveTargetsOfAsync(conversion, target, record.Id, tp.Records, ct))
                    targets.Add(new ConvertedTarget(t.Id, target.TitleVisibleTo(tp) ? t.Title : "", target.Key));
            }

            result.Add(new ConversionAvailability(conversion.Key, conversion.NameI18n, target.Key, target.NameI18n,
                reason is null, reason, lines, targets, toleranceHidden ? null : def.Lines?.TolerancePercent ?? 0) { GroupFields = groupFields, ToleranceHidden = toleranceHidden });
        }
        return ServiceResult.Success(result);
    }

    /// <summary>
    /// 來源明細的可轉狀況。Hidden：數量看不到；HiddenMessage：其他看不到的原因；Outside：查明細時有列不在讀者的範圍。
    /// </summary>
    private sealed record SourceLines(
        List<ConversionLineStatus>? Lines, bool Hidden = false, string? GroupFields = null, string? HiddenMessage = null, bool Outside = false);

    /// <summary>讀者看不到來源明細的容許比例（宣告了比例欄位才有看不看得到）；讀不到明細、找不到數量欄位時判斷不了，當看不到。</summary>
    private static bool ToleranceHidden(ConversionLines cfg, Module? sourceLine, EffectivePermissions? linePerms) =>
        sourceLine?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == cfg.Quantity.From) is not { } qtyField
        || qtyField.Config.ToleranceFieldId is not null && (linePerms is null || !TolerancePercent.VisibleTo(qtyField, sourceLine, linePerms));

    private async Task<SourceLines> LinesAsync(
        Conversion conversion, Module source, Module target, Record sourceRecord, Module? sourceLine, EffectivePermissions? linePerms, bool toleranceHidden,
        CancellationToken ct)
    {
        var cfg = conversion.Definition.Lines!;
        var targetLine = await modules.GetByKeyAsync(cfg.TargetModuleKey, includeChildren: true, ct);
        if (!sourceLine.IsReadable() || !targetLine.IsReadable()) return new SourceLines(null);
        var qtyField = sourceLine.Blocks.SelectMany(b => b.Fields).First(f => f.Id == cfg.Quantity.From);
        if (linePerms is not { } p || !p.CanSee(qtyField)) return new SourceLines(null, Hidden: true);
        // 分組（K-08）：讀者看得到分組欄位才算每列的分組值，前端只照這裡的結果預覽
        ConversionGrouper.Access? group = null;
        if (cfg.GroupBy is { Count: > 0 })
        {
            group = await grouper.AccessAsync(cfg, sourceLine, p, ct);
            if (group is null) return new SourceLines(null, HiddenMessage: MessageText.ConversionGroupHidden);
        }
        var sourceFields = sourceLine.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        if ((cfg.HeaderFromLines ?? []).Any(a => !sourceFields.TryGetValue(a.From, out var from) || !p.CanSee(from)))
            return new SourceLines(null, HiddenMessage: MessageText.ConversionAggregateHidden);
        // 明細條件依賴的欄位看不到（#525）：依它篩列會透露隱藏值，同分組欄位看不到
        if (await filter.ReaderAccessAsync(cfg, sourceLine, p, ct) is not { } whereView) return new SourceLines(null, HiddenMessage: MessageText.ConversionWhereHidden);

        var parentField = ModuleRelations.DetailFieldOf(sourceLine)!;
        if (await gate.OpenAsync(sourceLine, ct) is not { } view || await view.ByRefAsync(parentField, sourceRecord.Id, ct) is not { AnyOutside: false } inScope)
            return new SourceLines(null, Outside: true);
        var rows = inScope.Rows.OrderBy(r => r.Id).ToList();
        // fulfills（s2e §4.5）：佔量多算履約欄位的基準量與其他來源；依賴失效時不列明細（fail closed，送出時回 409）
        var (converted, broken) = await ConversionRemaining.ConvertedAsync(ledger, fulfills, conversion, target, targetLine, sourceRecord.Id, rows.Select(r => r.Id).ToList(), ct);
        if (broken is not null) return new SourceLines(null, Hidden: true);
        var list = new List<ConversionLineStatus>();
        await filter.PreloadAsync(sourceLine, whereView, rows.Select(r => r.VisibleValues), ct);
        foreach (var row in rows)
        {
            var values = row.VisibleValues;   // 上面各關都過了，用到的欄位都看得到；比例看不到時不用它算
            // 明細條件（D-09～D-13）：不符合的列不列、不計未轉量；已轉過後來不符合的列照樣不列（已轉量照算在帳本裡）
            // s3c K-11 含 anyOf；via 指向的記錄不在讀者資料範圍（null）也不列，不論符不符合（#525）
            if (await filter.ReaderMatchesAsync(cfg, sourceLine, whereView, values, ct) is not true) continue;
            var qty = ConversionLedger.NumberOf(values, qtyField.Key) ?? 0;
            var done = converted.GetValueOrDefault(row.Id);
            decimal? percent = toleranceHidden ? null : TolerancePercent.Of(qtyField, values, cfg.TolerancePercent) ?? 0;
            decimal? max = toleranceHidden ? null : Math.Max(0, ConversionRemaining.Limit(qtyField, values, cfg) - done);
            var title = row.Title ?? "";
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
        return new SourceLines(list, GroupFields: group is null ? null : grouper.FieldNames(group));
    }
}
