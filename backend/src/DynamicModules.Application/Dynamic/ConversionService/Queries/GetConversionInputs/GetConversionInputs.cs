using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ConversionService.Queries.GetConversionInputs;

public record GetConversionInputsRequest(long RecordId, string ConversionKey) : IRequest<ServiceResult>;

/// <summary>
/// 轉換時使用者得自己補的目標表頭欄位：用跟轉換相同的帶值規則組出表頭，對目標模組做一次不寫入的驗證，
/// 只留下「必填卻沒有值」且使用者自己能寫的欄位（使用者寫不了的欄位不檢查必填，不會擋住轉換）。回欄位鍵清單，欄位定義前端從目標模組取。
/// 依欄位分組（K-01）：分組值寫進的目標欄位是系統填入（同執行端），不列；依賴分組值的預設與必填逐組帶入該組的分組值再驗（s4p1 修正第一輪必修 3）。
/// </summary>
public class GetConversionInputsHandler(
    IConversionRepository conversions, IModuleRepository modules, IDynamicAccessGuard guard, RecordCreator creator,
    IntegrationConversionGate integrationGate, ConversionGrouper grouper, ConversionLineFilter filter, ConversionLedger ledger,
    TraceService.FulfillsOffset fulfills, IRecordGate gate)
    : IRequestHandler<GetConversionInputsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetConversionInputsRequest request, CancellationToken ct)
    {
        var conversion = await conversions.GetByKeyAsync(request.ConversionKey, ct);
        if (conversion is not { Active: true }) return ServiceResult.NotFound(ConvertRecordHandler.NotFound);
        // 整合讀不出來的說明帶積木包名稱與整合代號，授權都過了才回（#578，同轉換本身）
        var rejected = await integrationGate.RejectAsync(conversion, ct);
        if (rejected is { IsConflict: false }) return rejected;
        // 看不到這筆、或它不屬於這個轉換的來源模組，一律和不存在相同（#15），不能拿轉換代碼探測 id 屬於哪個模組
        if (await gate.FindAsync(request.RecordId, ct) is not { } seen
            || seen.ModuleId != conversion.SourceModuleId) return RecordReadGate.NotFound();
        var (record, source, perms) = (seen.SourceRow, seen.View.Module, seen.Perms);
        var target = await modules.GetByIdAsync(conversion.TargetModuleId, includeChildren: true, ct);
        if (!target.IsReadable()) return ServiceResult.NotFound(RecordMapper.ModuleNotFound);

        var addAccess = await guard.AuthorizeAsync(target, PermissionAction.Add, ct);
        if (addAccess.Permissions is not { } addPerms) return addAccess.Denied!;
        if (rejected is not null) return rejected;

        var def = conversion.Definition;
        var sourceFields = source.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var targetFields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var (values, systemKeys) = ConvertRecordHandler.CopyValues(
            def.Header.Copy, sourceFields, perms, targetFields, addPerms, RecordValueProcessor.Parse(record.ValuesJson), new Dictionary<string, JsonElement?>());
        var traceKey = $"f_{def.Header.SourceFieldId}";
        values[traceKey] = JsonSerializer.SerializeToElement(record.Id);
        systemKeys.Add(traceKey);

        var missing = new HashSet<string>();
        // 判斷完表頭之後單據被移出讀者的範圍：和看不到記錄相同（#547）
        if (await GroupValuesAsync(conversion, def.Lines, source, target, record, ct) is not var (groupKeys, groupSets)) return RecordReadGate.NotFound();
        if (groupSets.Count == 0)
            await creator.ValidateAsync(target, addPerms, values, null, ct, systemKeys.Union(groupKeys).ToHashSet(), requiredMissing: missing);
        foreach (var set in groupSets)
        {
            var groupValues = new Dictionary<string, JsonElement?>(values);
            foreach (var (k, v) in set) groupValues[k] = v;
            await creator.ValidateAsync(target, addPerms, groupValues, null, ct, systemKeys.Union(groupKeys).ToHashSet(), requiredMissing: missing);
        }
        missing.ExceptWith(groupKeys);
        var keys = target.Blocks.SelectMany(b => b.Fields).Where(f => missing.Contains(f.Key)).Select(f => f.Key).ToList();
        return ServiceResult.Success(keys);
    }

    /// <summary>
    /// 分組值寫進的目標表頭欄位鍵，與這張來源每一組的分組值（依讀者看得到的明細、只算符合明細條件、還有可轉量且分組值不空白的列；
    /// 可轉量與執行端同一判定 <see cref="ConversionRemaining"/>：已轉、fulfills 佔量、允許超轉）。已轉完的組不評估，免得逼使用者補別組不缺的欄位。
    /// 沒有分組或每列一張回空；讀者看不到分組欄位、數量欄位或明細條件依賴的欄位（#525）、fulfills 依賴失效時只回欄位鍵（轉換本身會 403／409）。
    /// </summary>
    private async Task<(HashSet<string> Keys, List<Dictionary<string, JsonElement?>> Sets)?> GroupValuesAsync(
        Conversion conversion, ConversionLines? cfg, Module source, Module target, Record record, CancellationToken ct)
    {
        var none = (new HashSet<string>(), new List<Dictionary<string, JsonElement?>>());
        if (cfg?.GroupBy is not { Count: > 0 } groupBy || groupBy is [{ Row: true }]) return none;
        var keys = groupBy.Where(g => g.To is not null).Select(g => $"f_{g.To}").ToHashSet();
        var sourceLine = await modules.GetByKeyAsync(cfg.SourceModuleKey, includeChildren: true, ct);
        if (sourceLine is null || !sourceLine.IsReadable()
            || (await guard.AuthorizeDetailAsync(source, sourceLine, PermissionAction.Read, ct)).Permissions is not { } linePerms
            || await grouper.AccessAsync(cfg, sourceLine, linePerms, ct) is not { Row: false } access)
            return (keys, []);
        var targetLine = await modules.GetByKeyAsync(cfg.TargetModuleKey, includeChildren: true, ct);
        if (targetLine is null || !targetLine.IsReadable()) return (keys, []);
        var parentField = ModuleRelations.DetailFieldOf(sourceLine)!;
        var qtyField = sourceLine.Blocks.SelectMany(b => b.Fields).First(f => f.Id == cfg.Quantity.From);
        // 數量欄位讀者看不到：不能依它的值決定評估哪幾組，否則回應的欄位清單會透露隱藏數量（轉換本身 403，同執行端）
        // 明細條件依賴的欄位（#525）同理
        if (!linePerms.CanSee(qtyField) || await filter.ReaderAccessAsync(cfg, sourceLine, linePerms, ct) is not { } whereView)
            return (keys, []);
        // 容許比例看不到（vg1 V2）：用「數量－已轉」判斷還有沒有剩，不用上限，欄位清單才不隨隱藏比例改變
        var toleranceVisible = TolerancePercent.VisibleTo(qtyField, sourceLine, linePerms);
        if (await gate.OpenAsync(sourceLine, ct) is not { } view || await view.ByRefAsync(parentField, record.Id, ct) is not { AnyOutside: false } inScope) return null;
        var rows = inScope.Rows.OrderBy(r => r.Id).ToList();
        var (converted, broken) = await ConversionRemaining.ConvertedAsync(ledger, fulfills, conversion, target, targetLine, record.Id, rows.Select(r => r.Id).ToList(), ct);
        if (broken is not null) return (keys, []);
        var sets = new List<Dictionary<string, JsonElement?>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await filter.PreloadAsync(sourceLine, whereView, rows.Select(r => r.VisibleValues), ct);
        foreach (var row in rows)
        {
            var lineValues = row.VisibleValues;
            if (await filter.ReaderMatchesAsync(cfg, sourceLine, whereView, lineValues, ct) is not true) continue;   // null：via 記錄不在讀者範圍（#525）
            var limit = toleranceVisible ? ConversionRemaining.Limit(qtyField, lineValues, cfg) : ConversionLedger.NumberOf(lineValues, qtyField.Key) ?? 0;
            if (limit - converted.GetValueOrDefault(row.Id) <= 0) continue;
            var g = await grouper.ValueAsync(access, row.Id, lineValues, ct);
            if (g.Hidden || g.Key is null || !seen.Add(g.Key)) continue;
            sets.Add(access.Parts.Select((p, i) => ($"f_{p.Key.To}", g.Values[i])).ToDictionary(x => x.Item1, x => x.Item2));
        }
        return (keys, sets);
    }
}
