using DynamicModules.Domain.Authorization;
using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>可手選的一列：Label 是「表頭標題 #列次 · 列標題」。</summary>
public sealed record LinePickCandidate(long Id, long HeaderId, string HeaderTitle, string LineNo, string Label, IReadOnlyDictionary<string, JsonElement?> Values);

/// <summary>
/// 挑選的環境：追溯列模組、表頭模組與呼叫者的權限（系統身分時權限為 null）。
/// 表頭模式（ParentField 為 null，s3c5 K-07 擴充）：目標不是明細模組（表頭追溯，例：收款明細挑發票），候選是目標記錄本身，
/// LineModule 與 HeaderModule 都是目標、兩份權限相同。追溯列是子表時 HeaderModule 是上一層明細（#539 修正第三輪）。
/// <see cref="HeaderRows"/>、<see cref="LineRows"/> 是讀表頭、讀列時套的範圍：授權取自根表頭，各層範圍的交集經每一層明細欄位逐層回到根表頭；系統身分時 null（不限）。
/// </summary>
public sealed record LinePickScope(Field Field, Module LineModule, Module HeaderModule, Field? ParentField,
    EffectivePermissions? HeaderPerms, EffectivePermissions? LinePerms, RecordScope? HeaderRows = null, RecordScope? LineRows = null)
{
    public bool HeaderMode => ParentField is null;
}

/// <summary>
/// 可手選明細追溯的候選判斷（s2e 設計 §4.3，T-25）：挑選端點與寫入驗證共用同一個判斷。候選＝追溯列模組中未刪除、表頭未刪除、
/// 呼叫者對表頭模組有 Read、明細模組授權（Read）、表頭在呼叫者的資料範圍內、表頭與明細的標題都可見、符合 headerGuard 與 where 的列。
/// 系統身分（asSystem）不看讀取權、資料範圍與標題可見性，仍驗 headerGuard 與 where。判斷不到（欄位停用、值不在）一律不符合。
/// 先查表頭（受範圍限制）再查列（V5 的兩次查詢做法），在記憶體依表頭標題、列次排序。
/// </summary>
public class LinePickSelector(IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, ConversionLineFilter filter)
{
    /// <summary>呼叫者讀不到表頭或明細（或標題看不到）時回 null：沒有任何候選。</summary>
    public async Task<LinePickScope?> ScopeAsync(Field field, bool asSystem, CancellationToken ct)
    {
        if (field.Config is not { LinePick: not null, RefTarget: { Kind: ReferenceTarget.ModuleKind } target }) return null;
        var line = await modules.GetByKeyAsync(target.Key, includeChildren: true, ct);
        // 追溯列所屬積木包關閉（模組唯讀）時不能再挑（同一般參照「目標模組唯讀不能選新值」）
        if (!line.IsWritable()) return null;
        if (ModuleRelations.DetailFieldOf(line!) is null && field.Config.Relation == ReferenceRelation.HeaderTrace)
        {
            if (asSystem) return new LinePickScope(field, line!, line!, null, null, null);
            if ((await guard.AuthorizeAsync(line!, PermissionAction.Read, ct)).Permissions is not { } perms || !line!.TitleVisibleTo(perms)) return null;
            return new LinePickScope(field, line, line, null, perms, perms, perms.Records, perms.Records);
        }
        if (ModuleRelations.DetailFieldOf(line!) is not { } parentField) return null;
        // 往上到根表頭（#539 修正第三輪）：追溯列是子表時，上一層明細與根表頭都要可寫（積木包開著）；任一層找不到就沒有候選
        if (await DetailChain.OfAsync(line!, async k => await modules.GetByKeyAsync(k, includeChildren: true, ct) is { } m && m.IsWritable() ? m : null)
            is not { } chain) return null;
        var header = chain.Layers[^2];
        if (asSystem) return new LinePickScope(field, line!, header, parentField, null, null);
        if (await chain.AuthorizeAsync(
                async m => (await guard.AuthorizeAsync(m, PermissionAction.Read, ct)).Permissions,
                async (parent, m) => (await guard.AuthorizeDetailAsync(parent, m, PermissionAction.Read, ct)).Permissions) is not { } layers) return null;
        var (headerPerms, linePerms) = (layers[^2], layers[^1]);
        if (!header.TitleVisibleTo(headerPerms) || !line!.TitleVisibleTo(linePerms)) return null;
        var both = DetailChain.Combined(layers);
        return new LinePickScope(field, line, header, parentField, headerPerms, linePerms, chain.At(chain.Layers.Count - 2, both), chain.OnTarget(both));
    }

    /// <summary>這一列能不能選（寫入驗證）；<paramref name="mine"/> 是 match 本單這邊的值（EqFieldId → 比對鍵）。</summary>
    public async Task<bool> IsSelectableAsync(Field field, long lineId, bool asSystem, CancellationToken ct, IReadOnlyDictionary<long, string?>? mine = null) =>
        await SelectableAsync(field, lineId, asSystem, ct, mine) is not null;

    /// <summary>
    /// 同 <see cref="IsSelectableAsync"/>，能選時交出那一列（<see cref="LinePickCandidate.Values"/> 是判斷時讀到的列值）；不能選回 null。
    /// 推得要沿用這份值，不另外再讀（#539 修正第一輪）：非系統身分時列值與範圍判斷是同一次查詢。
    /// </summary>
    public async Task<LinePickCandidate?> SelectableAsync(Field field, long lineId, bool asSystem, CancellationToken ct, IReadOnlyDictionary<long, string?>? mine = null) =>
        await ScopeAsync(field, asSystem, ct) is { } scope ? (await CandidatesAsync(scope, null, lineId, ct, mine)).FirstOrDefault() : null;

    /// <summary>
    /// 只比對 match（#516）：已挑好的列在本單這邊的值改了以後還符不符合。以系統身分讀追溯列與它的表頭，不看守衛、where 與讀取範圍
    /// （挑選當時已驗過；之後目標狀態改變不影響已挑的列）。缺值、欄位停用或列已不在一律不符合（fail closed）。
    /// </summary>
    public async Task<bool> MatchesAsync(Field field, long lineId, IReadOnlyDictionary<long, string?> mine, CancellationToken ct)
    {
        if (field.Config.LinePick?.Match is not { Count: > 0 } match || await ScopeAsync(field, asSystem: true, ct) is not { } scope) return false;
        if ((await records.ListByIdsAsync(scope.LineModule.Id, [lineId], ct)).FirstOrDefault() is not { } line) return false;
        var values = RecordValueProcessor.Parse(line.ValuesJson);
        IReadOnlyDictionary<string, JsonElement?>? headerValues = null;
        Field? Active(Module m, long id) => m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active);
        foreach (var m in match)
        {
            if (mine.GetValueOrDefault(m.EqFieldId) is not { Length: > 0 } want) return false;
            if (Active(scope.LineModule, m.FieldId) is { } onLine)
            {
                if (MatchKey(values.GetValueOrDefault(onLine.Key)) != want) return false;
            }
            else if (Active(scope.HeaderModule, m.FieldId) is { } onHeader)
            {
                if (headerValues is null)
                {
                    if (scope.HeaderMode) headerValues = values;
                    else if (HeaderOf(scope, line.Id, values) is { } hid
                             && (await records.ListByIdsAsync(scope.HeaderModule.Id, [hid], ct)).FirstOrDefault() is { } header)
                        headerValues = RecordValueProcessor.Parse(header.ValuesJson);
                    else return false;
                }
                if (MatchKey(headerValues.GetValueOrDefault(onHeader.Key)) != want) return false;
            }
            else return false;
        }
        return true;
    }

    /// <summary>
    /// 候選列，依表頭標題、列次遞增；<paramref name="onlyLineId"/> 只判斷那一列。有 match（s3c K-07）時 <paramref name="mine"/> 要帶齊本單這邊的值，
    /// 缺值或空值沒有候選（fail closed）；候選這邊的欄位在追溯列或其表頭，值的比對鍵相同才算符合。
    /// </summary>
    public async Task<IReadOnlyList<LinePickCandidate>> CandidatesAsync(LinePickScope scope, string? keyword, long? onlyLineId, CancellationToken ct,
        IReadOnlyDictionary<long, string?>? mine = null)
    {
        var pick = scope.Field.Config.LinePick!;
        var empty = Array.Empty<LinePickCandidate>();
        Field? Active(Module m, long id) => m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active);
        var matches = new List<(Field Field, bool OnHeader, string Want)>();
        foreach (var m in pick.Match ?? [])
        {
            if (mine?.GetValueOrDefault(m.EqFieldId) is not { Length: > 0 } want) return empty;
            // 比對的來源欄位呼叫者看不到時沒有候選（fail closed）：否則可自己傳值逐值探測隱藏欄位（候選的 ID、標題會洩漏）
            if (Active(scope.LineModule, m.FieldId) is { } onLine)
            {
                if (scope.LinePerms is { } lp && !lp.CanSee(onLine)) return empty;
                matches.Add((onLine, false, want));
            }
            else if (Active(scope.HeaderModule, m.FieldId) is { } onHeader)
            {
                if (scope.HeaderPerms is { } headerPerms && !headerPerms.CanSee(onHeader)) return empty;
                matches.Add((onHeader, true, want));
            }
            else return empty;
        }

        // 表頭：未刪除、在範圍內、符合 headerGuard（欄位停用＝判斷不到＝不符合）
        Field? guardField = null;
        if (pick.HeaderGuard is { } hg && (guardField = Active(scope.HeaderModule, hg.FieldId)) is null) return empty;
        if (pick.Where is { } w && (w.ViaFieldId is { } via && Active(scope.LineModule, via) is null || !await WhereFieldActiveAsync(scope, w, ct)))
            return empty;

        IReadOnlyList<Record> lines;
        Dictionary<long, Record> headers;
        // 非系統身分時，列與表頭的值都只採帶範圍那次查詢讀到的（#539 修正第一輪）：列以「範圍經各層明細欄位回到根表頭」查（修正第三輪），
        // 表頭以套到表頭那一層的範圍查；判斷之後推得、試算沿用這份值，不另外再讀
        async Task<IReadOnlyList<Record>> ScopedLinesAsync(IReadOnlyList<Record> found) =>
            scope.LineRows is not { } lineRows || found.Count == 0 ? found
                : (await records.ListInScopeAsync(scope.LineModule.Id, found.Select(l => l.Id).ToList(), lineRows, ct))
                    .Where(r => !r.DeleteFlag).OrderBy(r => r.Id).ToList();
        if (onlyLineId is { } only)
        {
            lines = await ScopedLinesAsync(await records.ListByIdsAsync(scope.LineModule.Id, [only], ct));
            var ids = lines.Select(l => HeaderOf(scope, l.Id, RecordValueProcessor.Parse(l.ValuesJson))).OfType<long>().ToList();
            headers = scope.HeaderMode ? lines.ToDictionary(h => h.Id)
                : scope.HeaderRows is not { } headerRows ? (await records.ListByIdsAsync(scope.HeaderModule.Id, ids, ct)).ToDictionary(h => h.Id)
                : (await records.ListInScopeAsync(scope.HeaderModule.Id, ids, headerRows, ct)).Where(r => !r.DeleteFlag).ToDictionary(h => h.Id);
        }
        else
        {
            // headerGuard 放進查詢，不把所有表頭載入記憶體再篩（審查建議 6）；下面逐列判斷仍保留，onlyLineId 路徑靠它
            IReadOnlyList<FieldValueIn> guardFilter = guardField is null ? []
                : [new FieldValueIn(guardField.Key, pick.HeaderGuard!.OptionIds.Select(o => $"opt_{o}").ToList())];
            headers = (await records.ListWhereValuesInAsync(scope.HeaderModule.Id, guardFilter, scope.HeaderRows ?? RecordScope.All, ct))
                .ToDictionary(h => h.Id);
            lines = headers.Count == 0 ? [] : scope.HeaderMode ? [.. headers.Values] : await ScopedLinesAsync(await records.ListByRefKeysAsync(scope.ParentField!.Id,
                headers.Keys.Select(k => k.ToString(CultureInfo.InvariantCulture)).ToList(), ct));
        }

        // 表頭的讀取範圍與明細的（取自表頭）都要成立；範圍一律經 SQL 判斷（主控決定 T-02）。上面讀列時已以兩者的交集經明細欄位回到表頭判斷
        // （表頭模式直接判斷），列查到就表示當下成立，不再另外查一次（#539 修正第一輪：分開查會讓判斷與值來自不同時間點）
        var result = new List<LinePickCandidate>();
        foreach (var line in lines)
        {
            var values = RecordValueProcessor.Parse(line.ValuesJson);
            if (HeaderOf(scope, line.Id, values) is not { } headerId || !headers.TryGetValue(headerId, out var header)) continue;
            if (guardField is not null && !InOptions(RecordValueProcessor.Parse(header.ValuesJson), guardField, pick.HeaderGuard!.OptionIds)) continue;
            if (pick.Where is { } where && !await filter.MatchesAsync(where, scope.LineModule, values, ct)) continue;
            if (matches.Count > 0)
            {
                var headerValues = matches.Any(m => m.OnHeader) ? RecordValueProcessor.Parse(header.ValuesJson) : null;
                if (matches.Any(m => MatchKey((m.OnHeader ? headerValues! : values).GetValueOrDefault(m.Field.Key)) != m.Want)) continue;
            }
            var lineNo = scope.HeaderMode ? "" : scope.LinePerms is { } lp ? RecordAutoNumbers.LineNoOf(scope.LineModule, lp, line.Id, values) : line.Id.ToString(CultureInfo.InvariantCulture);
            var label = scope.HeaderMode ? header.Title : $"{header.Title} #{lineNo} · {line.Title}";
            if (keyword is not null && !header.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                && !line.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(new LinePickCandidate(line.Id, headerId, header.Title, lineNo, label, values));
        }
        return result.OrderBy(c => c.HeaderTitle, StringComparer.Ordinal).ThenBy(c => c.HeaderId)
            .ThenBy(c => decimal.TryParse(c.LineNo, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : decimal.MaxValue)
            .ThenBy(c => c.Id).ToList();
    }

    private async Task<bool> WhereFieldActiveAsync(LinePickScope scope, ConversionLineWhere where, CancellationToken ct)
    {
        var holder = scope.LineModule;
        if (where.ViaFieldId is { } viaId)
        {
            var via = scope.LineModule.Blocks.SelectMany(b => b.Fields).First(f => f.Id == viaId);
            if (via.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } t
                || await modules.GetByKeyAsync(t.Key, includeChildren: true, ct) is not { } target) return false;
            holder = target;
        }
        return holder.Blocks.SelectMany(b => b.Fields).Any(f => f.Id == where.FieldId && f.Status == FieldStatus.Active);
    }

    /// <summary>match 的比對鍵：參照取目標鍵，數字取不帶尾零的數值，字串照原樣，布林 true／false；沒有值或空字串回 null。</summary>
    public static string? MatchKey(JsonElement? value)
    {
        if (value is not { } v || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (v.ValueKind == JsonValueKind.Object) return ReferenceHandler.KeyOf(v) is { Length: > 0 } k ? k : null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() is { Length: > 0 } s ? s : null,
            JsonValueKind.Number => v.GetDecimal().ToString("0.############################", CultureInfo.InvariantCulture),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => v.GetRawText(),
        };
    }

    private static long? HeaderOf(LinePickScope scope, long lineId, IReadOnlyDictionary<string, JsonElement?> values) =>
        scope.ParentField is null ? lineId
        : values.TryGetValue(scope.ParentField.Key, out var v) && v is { } h && ReferenceHandler.KeyOf(h) is { } k
            && long.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static bool InOptions(IReadOnlyDictionary<string, JsonElement?> values, Field field, IReadOnlyCollection<long> optionIds) =>
        values.TryGetValue(field.Key, out var v) && v is { ValueKind: JsonValueKind.String } s && optionIds.Any(o => s.GetString() == $"opt_{o}");
}
