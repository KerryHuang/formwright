using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Lookups;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Structures;
using MediatR;

namespace DynamicModules.Application.Dynamic.StructureService;

/// <summary>多層展開（s4p2 K-02）：從結構表頭的一筆記錄、數量與日期往下展開每一層元件。Qty、Date 省略＝底數、今天。</summary>
public record ExplodeStructureRequest(string Code, long Record, decimal? Qty, DateOnly? Date) : IRequest<ServiceResult>;

/// <summary>Status：ok（有日期當天的生效版本，或沒有下層）、none（元件沒有任何結構表頭）、noActive（有表頭但當天沒有生效版本）。</summary>
public sealed record ExplodeRow(
    int Level, long ComponentId, string ComponentTitle, decimal Qty, string? Unit, long? HeaderId, string? Label, string Status);

public sealed record ExplodeResponse(
    string Structure, long RecordId, string Title, string? Label, long? OutputId, string? OutputTitle, decimal Qty, string Date, List<ExplodeRow> Rows);

/// <summary>
/// 權限：根記錄讀不到（不存在、不屬於這個代號的任何結構、表頭模組沒有 Read、不在讀取範圍）一律 404 且回應相同，不透露記錄是否存在；
/// 確認根記錄讀得到之後，明細沒有 Read 或結構用到的欄位任一對讀者隱藏才 403（展開結果會透露它們的值）。
/// 下層只用讀者範圍內的表頭（看不到的版本當成不存在）；元件與單位的標題只在讀者看得到時帶出，否則是 #Id；
/// 起點記錄的標題同記錄回應：標題欄位或標題樣板用到的欄位對讀者隱藏時是空字串。
/// 同一個代號可能由不同應用程式宣告：依起點記錄的模組取那一份，沒有對應就當讀不到。明確給的數量要大於 0；結果超過 <see cref="MaxRows"/> 列整個 409，不回部分結果。
/// </summary>
public class ExplodeStructureHandler(
    StructureCatalog catalog, IDynamicAccessGuard guard, IRecordRepository records, References.LookupReader reader, Common.Time.IBusinessTime time)
    : IRequestHandler<ExplodeStructureRequest, ServiceResult>
{
    /// <summary>展開結果的列數上限（技術限制，防止一次回應過大）。</summary>
    public const int MaxRows = 2000;

    private sealed class TooManyRows : Exception;

    public async Task<ServiceResult> Handle(ExplodeStructureRequest request, CancellationToken ct)
    {
        if (request.Qty is <= 0)
            return ServiceResult.Invalid("qty", MessageRef.Of(MessageText.StructureQtyNotPositive));
        if (!await catalog.AnyAsync(request.Code, ct))
            return ServiceResult.NotFound(MessageRef.Of(MessageText.StructureNotFound), MessageText.StructureNotFound);
        // 根記錄讀不到的各種情況回同一個 404：先確認記錄存在、屬於這個代號的結構、表頭模組可讀、在讀取範圍，才看結構欄位與明細權限
        static ServiceResult Unreadable() => ServiceResult.NotFound(MessageRef.Of(MessageText.ResourceNotFound));
        var located = await records.GetAsync(request.Record, ct);
        if (located is null || located.DeleteFlag || await catalog.FindAsync(request.Code, located.ModuleId, ct) is not { } st) return Unreadable();
        var access = await guard.AuthorizeAsync(st.Header, PermissionAction.Read, ct);
        // 根記錄的值與標題只採範圍判斷那一次查詢讀到的（#539）；第一次讀取只用來找結構
        if (access.Denied is not null || await records.ReadInScopeAsync(access.Permissions!, st.Header, located, ct) is not { } root) return Unreadable();
        var lineAccess = await guard.AuthorizeDetailAsync(st.Header, st.Lines, PermissionAction.Read, ct);
        if (lineAccess.Denied is { } lineDenied) return lineDenied;
        var perms = access.Permissions!;
        var linePerms = lineAccess.Permissions!;
        var headerFields = new[] { st.Output, st.Base, st.Date, st.Status, st.Label }.OfType<Field>();
        var lineFields = new[] { st.Component, st.Qty, st.Scrap, st.Unit }.OfType<Field>();
        if (headerFields.Any(f => !perms.CanSee(f)) || lineFields.Any(f => !linePerms.CanSee(f))) return ServiceResult.Forbidden();

        var date = request.Date ?? time.Today;
        var rootValues = RecordValueProcessor.Parse(root.ValuesJson);
        var qty = request.Qty ?? ResolvedStructure.Number(rootValues.GetValueOrDefault(st.Base.Key)) ?? 0;

        // 讀者範圍內的全部表頭，依產出分組
        var headers = (await records.ListWhereValuesInAsync(st.Header.Id, [], perms.HeaderScope(st.Header), ct)).Where(r => !r.DeleteFlag)
            .Select(r => (r.Id, Values: RecordValueProcessor.Parse(r.ValuesJson))).ToList();
        var byOutput = headers.Where(h => ResolvedStructure.RefId(h.Values.GetValueOrDefault(st.Output.Key)) is not null)
            .GroupBy(h => ResolvedStructure.RefId(h.Values.GetValueOrDefault(st.Output.Key))!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());
        var valuesById = headers.ToDictionary(h => h.Id, h => h.Values);
        valuesById[root.Id] = rootValues;

        // 明細列只採「範圍經明細欄位回到表頭」那一次查詢讀到的（#539 修正第一輪）；一律查表頭未刪除且在範圍內（修正第二輪）
        var linesScope = perms.Records.And(linePerms.Records).UnderParent(st.LinesParent);
        var expanded = new HashSet<long>();
        // 明細列因表頭當下不在範圍內被排除時記在這裡（修正第三輪）：表頭中途移出又移回時，最後的確認會通過但明細已少一段
        var loss = new ScopeLoss();
        var rows = new List<ExplodeRow>();
        var titles = new Dictionary<long, string>();
        try
        {
            await ExpandAsync(root.Id, qty, 1, [ResolvedStructure.RefId(rootValues.GetValueOrDefault(st.Output.Key)) ?? 0]);
        }
        catch (TooManyRows)
        {
            return ServiceResult.Conflict(MessageRef.Of(MessageText.StructureExplodeTooLarge, MaxRows), MessageText.StructureExplodeTooLarge);
        }
        // 展開完再確認展開過的表頭都還讀得到（#539 修正第二輪）：中途有表頭移出範圍或被刪除時明細會少一段，不回內容不完整的結果，
        // 與根記錄讀不到同一個 404
        if (loss.Lost || (await records.ListVisibleIdsAsync(st.Header.Id, expanded.ToList(), perms.Records.And(linePerms.Records), ct)).Count != expanded.Count)
            return Unreadable();
        var outputId = ResolvedStructure.RefId(rootValues.GetValueOrDefault(st.Output.Key));
        var title = st.Header.TitleVisibleTo(perms) ? root.Title : "";
        return ServiceResult.Success(new ExplodeResponse(st.Code, root.Id, title, LabelOf(rootValues), outputId,
            outputId is { } o ? await TitleAsync(o) : null, qty, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), rows));

        string? LabelOf(IReadOnlyDictionary<string, System.Text.Json.JsonElement?> values) =>
            st.Label is { } l && values.GetValueOrDefault(l.Key) is { ValueKind: System.Text.Json.JsonValueKind.String } s ? s.GetString() : null;

        async Task<string> TitleAsync(long id)
        {
            if (!titles.TryGetValue(id, out var title))
                titles[id] = title = await reader.VisibleTitleAsync(id, ct) ?? $"#{id.ToString(CultureInfo.InvariantCulture)}";
            return title;
        }

        async Task ExpandAsync(long headerId, decimal parentQty, int level, HashSet<long> path)
        {
            if (level > StructureGraph.MaxDepth + 1) return;
            expanded.Add(headerId);
            var values = valuesById[headerId];
            var baseQty = ResolvedStructure.Number(values.GetValueOrDefault(st.Base.Key)) ?? 0;
            var lines = loss.Rows(await records.ListByRefInScopeAsync(st.LinesParent.Id, headerId.ToString(CultureInfo.InvariantCulture), linesScope, ct))
                .Select(r => RecordValueProcessor.Parse(r.ValuesJson)).ToList();
            foreach (var line in lines)
            {
                if (ResolvedStructure.RefId(line.GetValueOrDefault(st.Component.Key)) is not { } component) continue;
                var need = StructureGraph.Requirement(parentQty, ResolvedStructure.Number(line.GetValueOrDefault(st.Qty.Key)) ?? 0, baseQty,
                    st.Scrap is { } scrap ? ResolvedStructure.Number(line.GetValueOrDefault(scrap.Key)) : null);
                var rounded = Math.Round(need ?? 0, 6, MidpointRounding.AwayFromZero) / 1.000000m;
                string? unit = null;
                if (st.Unit is { } u)
                    unit = u.Type == FieldType.Reference
                        ? ResolvedStructure.RefId(line.GetValueOrDefault(u.Key)) is { } unitId ? await TitleAsync(unitId) : null
                        : LookupMatch.KeyOf(line.GetValueOrDefault(u.Key));
                var candidates = byOutput.GetValueOrDefault(component) ?? [];
                var picked = StructureGraph.PickVersion(candidates.Where(c => st.IsActive(c.Values))
                    .Select(c => (c.Id, ResolvedStructure.DateOf(c.Values.GetValueOrDefault(st.Date.Key)))), date);
                var status = picked is not null ? "ok" : candidates.Count > 0 ? "noActive" : "none";
                if (rows.Count >= MaxRows) throw new TooManyRows();
                rows.Add(new ExplodeRow(level, component, await TitleAsync(component), rounded, unit, picked,
                    picked is { } p ? LabelOf(valuesById[p]) : null, status));
                if (picked is { } next && path.Add(component))
                {
                    await ExpandAsync(next, rounded, level + 1, path);
                    path.Remove(component);
                }
            }
        }
    }
}
