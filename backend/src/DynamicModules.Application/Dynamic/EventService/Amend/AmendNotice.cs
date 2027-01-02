using System.Text.Json;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.EventService.Amend;

/// <summary>
/// 一筆不能自動調整的下游（s2f 設計 §6.3）。只帶原料，不帶組好的文字：每位收件人看得到的不一樣，由 <see cref="AmendNotifier"/> 逐人組（#618）。
/// </summary>
/// <param name="Reopen">「需重新開立」才有；狀態與欄位差異都不帶。</param>
/// <param name="State">下游目前的狀態；沒有流程或讀不到是 null。</param>
public sealed record AmendNotice(long TargetId, AmendNoticeReopen? Reopen, I18nText? State, IReadOnlyList<AmendNoticeChange> Changes);

/// <summary>
/// 下游已取消或刪除，但來源列還要：<paramref name="LineSeq"/> 是列次。送不送由 <paramref name="Inputs"/> 的欄位決定，指得出是哪一張下游就等於說出那一列有數量，
/// 所以依據有一個看不到就只給一句不指名的提示，不帶狀態與筆數。
/// </summary>
public sealed record AmendNoticeReopen(int LineSeq, AmendInputs Inputs);

/// <summary>下游一個欄位的舊值與新值。兩個值都由來源算出，所以 <paramref name="Inputs"/> 的每個欄位與 <paramref name="Field"/> 都看得到才能說。</summary>
public sealed record AmendNoticeChange(Field Field, string Old, string New, AmendInputs Inputs);

/// <summary>算出一個值讀了哪些東西：來源表頭與明細的欄位，經參照讀到的記錄的欄位，查表的模組的欄位（查表要整個模組都讀得到，沒有符合的列也是一種結果）。</summary>
public sealed record AmendInputs(IReadOnlySet<long> Header, IReadOnlySet<long> Line,
    IReadOnlyList<(string ModuleKey, IReadOnlySet<long> RecordIds, long FieldId)> Via, IReadOnlyList<(string ModuleKey, IReadOnlySet<long> FieldIds)> Lookups)
{
    /// <summary>只看來源列的一個欄位。</summary>
    public static AmendInputs OfLine(long fieldId) => new(new HashSet<long>(), new HashSet<long> { fieldId }, [], []);

    /// <param name="rows">算新舊兩個值時各自的（表頭, 明細列）。</param>
    public static AmendInputs Of(EventSet set, Module source, Module line,
        IReadOnlyList<(IReadOnlyDictionary<string, JsonElement?> Header, IReadOnlyDictionary<string, JsonElement?> Line)> rows)
    {
        var header = new HashSet<long>();
        var lines = new HashSet<long>();
        var via = new List<(string, IReadOnlySet<long>, long)>();
        var lookups = new List<(string, IReadOnlySet<long>)>();
        foreach (var s in set.Chain ?? [new EventSource(set.From, set.Formula, set.Const, set.Lookup)])
        {
            From(s.From);
            if (s.Formula is { } formula)
            {
                (formula.Side == "line" ? lines : header).UnionWith(FormulaReferences.FieldIds(formula.Expr));
                header.UnionWith(FormulaReferences.ParentFieldIds(formula.Expr));
            }
            if (s.Lookup is not { } lookup) continue;
            lookups.Add((lookup.ModuleKey, new[] { lookup.ValueFieldId, lookup.ActiveFieldId ?? lookup.ValueFieldId }.Concat(lookup.Match.Select(m => m.FieldId)).ToHashSet()));
            foreach (var m in lookup.Match) From(m.From);
        }
        return new AmendInputs(header, lines, via, lookups);

        void From(EventFrom? from)
        {
            // 命名結果與 $row、$self 是記錄 Id，不是來源的欄位值
            if (from is null or { As: not null } or { Row: true }) return;
            var onLine = from.Side == "line";
            (onLine ? lines : header).Add(from.ViaFieldId ?? from.FieldId);
            if (from.ViaFieldId is not { } viaId) return;
            var target = (onLine ? line : source).Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == viaId)?.Config.RefTarget?.Key ?? "";
            via.Add((target, rows.Select(r => EffectApplier.ReferenceId((onLine ? r.Line : r.Header).GetValueOrDefault($"f_{viaId}"))).OfType<long>().ToHashSet(), from.FieldId));
        }
    }
}

/// <summary>一位收件人看得到什麼；判斷不了的一律當看不到。</summary>
internal sealed class AmendNoticeReader(
    IRecordGate gate, SharedRows rows, Func<string, Task<Module?>> moduleOf, IModuleView? source, VisibleRecord? sourceRow, IModuleView? line)
{
    /// <summary>來源單據；看不到是 null。</summary>
    public VisibleRecord? Source => sourceRow;

    public async Task<bool> SeesAsync(AmendInputs inputs, CancellationToken ct)
    {
        if (source is null || sourceRow is null || line is null || !Sees(source, inputs.Header) || !Sees(line, inputs.Line)) return false;
        foreach (var (key, ids, fieldId) in inputs.Via)
            if (await OpenAsync(key, ct) is not { } view || !Sees(view, [fieldId])
                || !view.Unrestricted && !ids.IsSubsetOf((await rows.ByIdsAsync(view, ids, ct)).Keys)) return false;
        foreach (var (key, fieldIds) in inputs.Lookups)
            if (await OpenAsync(key, ct) is not { Unrestricted: true } view || !Sees(view, fieldIds)) return false;
        return true;
    }

    private async Task<IModuleView?> OpenAsync(string key, CancellationToken ct) =>
        await moduleOf(key) is { } module ? await gate.OpenReferencedAsync(module, false, false, ct) : null;

    private static bool Sees(IModuleView view, IEnumerable<long> fieldIds)
    {
        var visible = view.Module.Blocks.SelectMany(b => b.Fields).Where(view.CanSee).Select(f => f.Id).ToHashSet();
        return fieldIds.All(visible.Contains);
    }
}
