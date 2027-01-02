using DynamicModules.Domain.Authorization;
using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Lookups;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 查表的讀取（s2g1 C-01）。本模組與表頭的值以 Field.Key 為鍵。一般情形照操作者對查表模組的讀取權、資料範圍與欄位可見度
/// （看不到當成沒查到）；AsSystem 時只讀需要的那一個值，不看權限。
/// </summary>
public class LookupReader(IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, IRecordGate gate, Common.Time.IBusinessTime time,
    GrantEpoch epoch)
{
    private readonly Dictionary<long, Module?> _modules = new();
    private int? _seen;

    public static string KeyOfField(long fieldId) => $"f_{fieldId.ToString(CultureInfo.InvariantCulture)}";

    public virtual async Task<JsonElement?> ValueAsync(
        Module module, Field field, LookupConfig lookup, IReadOnlyDictionary<string, JsonElement?> row,
        IReadOnlyDictionary<string, JsonElement?>? header, long? selfId, CancellationToken ct) =>
        (await HitAsync(module, field, lookup, row, header, selfId, ct))?.Value;

    /// <summary>
    /// 同 <see cref="ValueAsync"/>，另帶查到那一列的日期（查表有 date 條件時；基準值沒有日期）。查不到回 null。
    /// 查表提示（tx1a §5.4 第 5 點）要比對查到的日期與單據日期。
    /// </summary>
    public async Task<LookupHit?> HitAsync(
        Module module, Field field, LookupConfig lookup, IReadOnlyDictionary<string, JsonElement?> row,
        IReadOnlyDictionary<string, JsonElement?>? header, long? selfId, CancellationToken ct)
    {
        if (lookup.ValueFieldId is not { } valueId) return null;
        // 沒有查表條件的列（任一來源空白）：取基準值（計畫 P-05）
        if (Conditions(lookup, row, header, selfId) is not { } conditions)
            return lookup.Baseline?.Value is { } fallback ? new LookupHit(fallback, null) : null;
        LookupSource? baseline = null;
        if (lookup.Baseline is { Value: { } baseValue, OnFieldId: { } on } && LookupMatch.KeyOf(row.GetValueOrDefault(KeyOfField(on))) is { } chosen)
        {
            (var compared, baseline) = await BaselineAsync(lookup, row, ct);
            if (chosen == LookupMatch.KeyOf(compared)) return new LookupHit(baseValue, null, null, baseline);
        }

        DateOnly? onOrBefore = null;
        if (lookup.Date is { } date)
        {
            onOrBefore = DateOf((date.Parent ? header : row)?.GetValueOrDefault(KeyOfField(date.OnOrBeforeFieldId)));
            // 日期空白時退回今天（s4p2 C-01 擴充，宣告 orToday 的查表才這樣；否則查不到）
            if (onOrBefore is null && date.OrToday) onOrBefore = time.Today;
            if (onOrBefore is null) return null;
        }
        if (await ModuleAsync(lookup.ModuleId, ct) is not { } source) return null;
        var access = lookup.AsSystem ? null : await ReadAccessAsync(source, ct);
        var perms = access?.Perms;
        // 取記錄本身（$id）不讀任何欄位，只看讀取權與資料範圍；其餘取值欄位要看得到
        if (!lookup.AsSystem && (perms is null || !lookup.ValueIsSelf && (Find(source, valueId) is not { } visible || !perms.CanSee(visible)))) return null;
        // 比對與日期欄位也要看得到：只看得到取值時，依隱藏欄位挑出的結果仍會透露隱藏的值（同事件查表 I-09）
        if (!lookup.AsSystem && lookup.ValueIsSelf
            && lookup.Match.Select(m => m.FieldId).Concat(lookup.Date is { } dd ? [dd.FieldId] : []).Any(id => Find(source, id) is not { } f || !perms!.CanSee(f)))
            return null;

        var found = await RowsAsync(source, conditions, ct, access?.Rows ?? RecordScope.All);
        var versions = found.ToDictionary(r => r.Record.Id, r => r.Record.RowVersion);
        var rows = found
            .Select(r => new LookupRow(r.Record.Id,
                lookup.Date is { } d ? DateOf(r.Values.GetValueOrDefault(KeyOfField(d.FieldId))) : null,
                r.Record.ModifiedTime ?? r.Record.CreatedTime,
                lookup.ValueIsSelf ? JsonSerializer.SerializeToElement(r.Record.Id) : r.Values.GetValueOrDefault(KeyOfField(valueId))))
            .ToList();
        return LookupMatch.Pick(rows, onOrBefore).Row is { } hit ? new LookupHit(hit.Value, hit.Date, new LookupSource(hit.Id, versions[hit.Id]), baseline) : null;
    }

    /// <summary>查表列欄位 Id → 要等於的值；任一本模組（表頭、本筆）來源空白回 null。</summary>
    public static List<(long FieldId, string Value)>? Conditions(
        LookupConfig lookup, IReadOnlyDictionary<string, JsonElement?> row, IReadOnlyDictionary<string, JsonElement?>? header, long? selfId)
    {
        var conditions = new List<(long, string)>();
        foreach (var match in lookup.Match)
        {
            var value = match switch
            {
                { EqSpecial: LookupMatchItem.Self } => selfId?.ToString(CultureInfo.InvariantCulture),
                { EqFieldId: { } eq } => LookupMatch.KeyOf((match.EqParent ? header : row)?.GetValueOrDefault(KeyOfField(eq))),
                _ => LookupMatch.KeyOf(match.Const)
            };
            if (value is null) return null;
            conditions.Add((match.FieldId, value));
        }
        return conditions;
    }

    /// <summary>基準值：有 RefFieldId 時讀它指向的記錄，否則是本模組欄位這次的值。</summary>
    public async Task<JsonElement?> BaselineValueAsync(LookupConfig lookup, IReadOnlyDictionary<string, JsonElement?> row, CancellationToken ct) =>
        (await BaselineAsync(lookup, row, ct)).Value;

    /// <summary>同上，另帶讀的是哪一筆的哪個版本；值在本列上或參照空白時沒有，有參照卻讀不到時是 <see cref="LookupSource.Unread"/>。</summary>
    private async Task<(JsonElement? Value, LookupSource? Source)> BaselineAsync(
        LookupConfig lookup, IReadOnlyDictionary<string, JsonElement?> row, CancellationToken ct)
    {
        if (lookup.Baseline is not { } baseline) return default;
        if (baseline.RefFieldId is not { } refId) return (row.GetValueOrDefault(KeyOfField(baseline.FieldId)), null);
        if (LookupMatch.KeyOf(row.GetValueOrDefault(KeyOfField(refId))) is not { } refKey) return default;
        if (!long.TryParse(refKey, NumberStyles.None, CultureInfo.InvariantCulture, out var recordId)) return (null, LookupSource.Unread(0));
        var record = await records.GetAsync(recordId, ct);
        if (record is null || record.DeleteFlag || await ModuleAsync(record.ModuleId, ct) is not { } target
            || Find(target, baseline.FieldId) is not { } field) return (null, LookupSource.Unread(recordId));
        if (!lookup.AsSystem)
        {
            // 照讀者權限時，值只採範圍判斷那一次查詢讀到的（#539）；第一次讀取只用來定位所屬模組
            if (await ReadAccessAsync(target, ct) is not { } access || !access.Perms.CanSee(field)
                || await records.ReadInScopeAsync(access.Rows, record, ct) is not { } seen) return (null, LookupSource.Unread(recordId));
            record = seen;
        }
        return (RecordValueProcessor.Parse(record.ValuesJson).GetValueOrDefault(field.Key), new LookupSource(record.Id, record.RowVersion));
    }

    public async Task<Module?> ModuleAsync(long moduleId, CancellationToken ct)
    {
        if (epoch.RequestChanged(ref _seen)) _modules.Clear();   // 定義跟著請求換代重讀（#638）
        if (!_modules.TryGetValue(moduleId, out var module))
            _modules[moduleId] = module = await modules.GetByIdAsync(moduleId, includeChildren: true, ct);
        return module;
    }

    /// <summary>符合全部條件的未刪除列（<paramref name="scope"/> 是讀取範圍，null＝不限，只給系統身分）。資料庫端只用參照欄位預篩（布林等型別在 JSON 裡的文字形式依資料庫不同），其餘在記憶體比。</summary>
    internal async Task<List<(Record Record, Dictionary<string, JsonElement?> Values)>> RowsAsync(
        Module source, IReadOnlyList<(long FieldId, string Value)> conditions, CancellationToken ct, RecordScope? scope = null)
    {
        var filters = conditions.Where(c => Find(source, c.FieldId) is { Type: FieldType.Reference })
            .Select(c => new FieldValueIn(KeyOfField(c.FieldId), [c.Value])).ToList();
        return (await records.ListWhereValuesInAsync(source.Id, filters, scope ?? RecordScope.All, ct))
            .Select(r => (Record: r, Values: RecordValueProcessor.Parse(r.ValuesJson)))
            .Where(r => conditions.All(c => LookupMatch.KeyOf(r.Values.GetValueOrDefault(KeyOfField(c.FieldId))) == c.Value))
            .ToList();
    }

    /// <summary>
    /// 錯誤訊息用的標題（查表候選、被引用鎖定）。守衛以系統身分判斷，但只有操作者讀得到那筆記錄（讀取權、資料範圍、標題欄位可見）
    /// 時才帶標題，否則回 null，訊息改用 Id。事件回寫等系統身分下的寫入也照原操作者判斷：錯誤會原樣回給操作者。只影響訊息，不影響守衛。
    /// </summary>
    public async Task<string?> VisibleTitleAsync(long id, CancellationToken ct) => (await gate.FindAnyAsync(id, ct))?.Title;

    /// <summary>
    /// 操作者對這個模組的讀取權與列的範圍：明細與子表的權限來自根表頭，列要逐層連回未刪除的根表頭（#547）。
    /// 找不到上層、上層停用或任一層沒有權限回 null。
    /// </summary>
    public Task<DetailAccess?> ReadAccessAsync(Module source, CancellationToken ct) =>
        DetailChain.AuthorizedAsync(source, modules, guard, PermissionAction.Read, ct);

    private static Field? Find(Module module, long fieldId) =>
        module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId && f.Status == FieldStatus.Active);

    private static DateOnly? DateOf(JsonElement? v) =>
        LookupMatch.KeyOf(v) is { } text && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;
}

/// <summary>查表讀到的是哪一筆的哪個版本。要對外說明時，讀者以自己的範圍重讀同一筆，版本相同才算看到同一個內容。</summary>
public sealed record LookupSource(long RecordId, string Version)
{
    /// <summary>有指到記錄但讀不到：沒有版本對得上，不能拿來說明。</summary>
    public static LookupSource Unread(long recordId) => new(recordId, "");

    public bool Matches(Common.Visibility.VisibleRecord? seen) => Version.Length > 0 && seen?.Id == RecordId && seen.Version == Version;
}

/// <summary>
/// 查表結果：值、那一列的日期（沒有 date 條件或取基準值時是 null）、查到的那一列（取基準值時是 null），
/// 與基準比較讀到的目標記錄（沒有比較、或基準在本列上時是 null；比較結果不相等也帶，走到查表本身就是比較的結果）。
/// </summary>
public sealed record LookupHit(JsonElement? Value, DateOnly? Date, LookupSource? Row = null, LookupSource? Baseline = null);
