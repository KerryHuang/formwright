using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.OpsService.RulePause;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>建立含明細的記錄（s3c K-01）：依明細樣板組出目標明細列，與表頭在同一個建立請求寫入。</summary>
public partial class EffectApplier
{
    /// <summary>組好的明細列（目標明細模組代號 → 列），與「取值鏈或查表讀空」的列欄位錯誤鍵 → 欄位（必填擋下時轉成 409）。</summary>
    private sealed record PlannedDetails(Dictionary<string, List<DetailRowInput>> Rows, Dictionary<string, Field> EmptyChained);

    /// <summary>
    /// 依樣板順序組明細列：沒有 each 的樣板建一列（讀來源表頭）；有 each 時逐來源明細各一列（照 eachWhere 判斷）。
    /// skipIfZero 的欄位全部是 0 或空白時那一列不建。列數上限由建立流程的明細列上限政策檢查。
    /// </summary>
    private async Task<(PlannedDetails? Details, ServiceResult? Failure)> PlanDetailsAsync(
        EffectRun run, EventEffect fx, Module target, CancellationToken ct)
    {
        var rows = new Dictionary<string, List<DetailRowInput>>();
        var emptyChained = new Dictionary<string, Field>();
        var targetDetails = await Modules.ListDetailModulesAsync(target.Key, ct);
        var sourceDetails = await Modules.ListDetailModulesAsync(run.SourceModule.Key, ct);
        foreach (var line in fx.Lines ?? [])
        {
            var child = targetDetails.FirstOrDefault(d => d.Child.Key == line.ModuleKey).Child;
            if (child is null || await Modules.GetByIdAsync(child.Id, includeChildren: true, ct) is not { } lineTarget)
                return (null, ServiceResult.Conflict($"目標沒有明細模組「{line.ModuleKey}」", RuleErrorCodes.EffectMissingDetail));

            var sources = new List<(long ItemKey, IReadOnlyDictionary<string, JsonElement?>? Values, Module? Module)>();
            if (string.IsNullOrEmpty(line.Each)) sources.Add((0, null, null));
            else
            {
                var (each, parentField) = sourceDetails.FirstOrDefault(d => d.Child.Key == line.Each);
                if (each is null || await Modules.GetByIdAsync(each.Id, includeChildren: true, ct) is not { } eachModule)
                    return (null, ServiceResult.Conflict($"來源沒有明細模組「{line.Each}」", RuleErrorCodes.EffectMissingDetail));
                var missing = new List<MissingEach>();
                var sourceRows = (await Records.ListByRefAsync(parentField.Id, run.SourceRecordId.ToString(CultureInfo.InvariantCulture), ct))
                    .Where(r => !r.DeleteFlag).OrderBy(r => r.Id).ToList();
                for (var i = 0; i < sourceRows.Count; i++)
                {
                    var values = RecordService.RecordValueProcessor.Parse(sourceRows[i].ValuesJson);
                    var verdict = await EachWhereAsync(line.EachWhere, eachModule, values, ct);
                    if (verdict is EachVerdict.Skip) continue;
                    if (verdict is EachVerdict.Missing { } m) { missing.Add(new MissingEach(i + 1, sourceRows[i].Id, values, m.Where)); continue; }
                    sources.Add((sourceRows[i].Id, values, eachModule));
                }
                if (missing.Count > 0) return (null, await EachValueMissingAsync(run, eachModule, missing, line.EachWhere ?? [], ct));
            }

            var fields = lineTarget.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
            foreach (var (itemKey, values, module) in sources)
            {
                var (built, error) = await BuildSetsAsync(run, line.Set ?? [], lineTarget, module, values, ct, itemKey);
                if (error is not null) return (null, ServiceResult.Conflict(error, error.Key));
                if (line.SkipIfZero is { Count: > 0 } skip
                    && skip.All(id => !fields.TryGetValue(id, out var f) || IsZeroOrBlank(built.GetValueOrDefault(f.Key)))) continue;
                if (!rows.TryGetValue(lineTarget.Key, out var list)) rows[lineTarget.Key] = list = [];
                foreach (var s in (line.Set ?? []).Where(s => (s.Chain is not null || s.Lookup is not null) && fields.ContainsKey(s.To)))
                    if (built.GetValueOrDefault(fields[s.To].Key) is null)
                        emptyChained[$"details.{lineTarget.Key}[{list.Count}].{fields[s.To].Key}"] = fields[s.To];
                list.Add(new DetailRowInput(null, built, null, SystemKeys: built.Keys.ToHashSet()));
            }
        }
        return (new PlannedDetails(rows, emptyChained), null);
    }

    private static bool IsZeroOrBlank(JsonElement? v) => IsBlank(v) || IsZero(v);

    /// <summary>
    /// 明細列裡取值鏈或查表讀空、被必填擋下（錯誤鍵全在讀空的欄位上）時，同表頭一樣轉成 409「自動動作的某欄位沒有可用的值」；
    /// 原操作者看不到那個欄位時只列必填訊息，不帶欄位名稱。
    /// </summary>
    private async Task<ServiceResult?> DetailEmptyRequiredAsync(EffectRun run, PlannedDetails? details, ServiceResult created, CancellationToken ct)
    {
        if (details is null || created is not { IsSuccess: false, IsInvalid: true } || created.Errors.Count == 0) return null;
        if (!created.Errors.Keys.All(details.EmptyChained.ContainsKey)) return null;
        var field = details.EmptyChained[created.Errors.Keys.First()];
        return await Modules.GetByIdAsync(field.ModuleId, includeChildren: true, ct) is { } module && await OperatorSeesAsync(module, null, field, ct)
            ? ServiceResult.Conflict(MessageRef.Of(MessageText.EventValueMissing, run.Event.NameI18n, field.LabelI18n))
            : ServiceResult.Conflict(string.Join("；", created.Errors.SelectMany(e => e.Value)));
    }

    /// <summary>
    /// 沖銷非流水帳的目標（s3c K-01）：被沖的效果用明細樣板建的記錄，沖銷＝刪除表頭（明細跟著表頭刪）。
    /// 事實記在本記錄，ItemKey 與目標都是被刪的表頭。使用者先刪掉的沒有東西可刪、不補事實，但標記它的刪除批次已沖銷，
    /// 之後不能還原（階段 5 設計 §8.1、U-14）；早已永久清除的略過。
    /// </summary>
    private async Task<ServiceResult?> DeleteCreatedAsync(EffectRun run, EventEffect fx, long ofSource, CancellationToken ct)
    {
        foreach (var fact in await Facts.ListByEffectAsync(fx.OfEvent!, fx.OfEffect!, ofSource, ct))
        {
            if (await Facts.FindAsync(run.Event.Key, fx.Code, run.SourceRecordId, fact.TargetRecordId, ct) is not null) continue;
            if (await Records.GetAsync(fact.TargetRecordId, ct) is not { DeleteFlag: false } original)
            {
                if (await DeleteBatches.FindOpenByRecordAsync(fact.TargetRecordId, ct) is { ReversedUtc: null } batch)
                {
                    batch.ReversedUtc = Clock.GetUtcNow().UtcDateTime;
                    batch.TouchRowVersion();
                    await Uow.CommitAsync(ct);
                }
                continue;
            }
            var deleted = await Writer.DeleteAsync(run.OwnerUserId, original.Id, original.RowVersion, ct);
            if (!deleted.IsSuccess) return deleted;
            AddFact(run, fx, original.Id, original.Id);
            await CommitFactsAsync(ct);
        }
        return null;
    }
}
