using DynamicModules.Domain.Authorization;
using DynamicModules.Persistence.Dynamic.Dialects;

namespace DynamicModules.Persistence.Dynamic.Query;

/// <summary>
/// 把範圍物件（<see cref="RecordScope"/>）翻成 raw SQL 述詞（HRM 設計 §8.4），清單、看板、報表共用這一份。
/// 值一律走參數（由呼叫端的 add 產生參數名）；子查詢別名由這裡依序編號，不和呼叫端撞名（前綴 sc）。
/// 不認得的條件項型別直接拋錯（不放行，fail closed）。
/// </summary>
internal sealed class ScopeSql(Func<object, string> add, ISqlDialect dialect)
{
    private int _n;

    /// <summary>述詞（不含前導 AND）；範圍不限時回 null。</summary>
    public string? Where(RecordScope scope, string alias) =>
        scope.IsAll ? null : string.Join(" AND ", scope.Clauses.Select(c => Clause(c, alias)));

    private string Clause(IReadOnlyList<ScopeTerm> terms, string alias) =>
        terms.Count == 0 ? "1 = 0" : "(" + string.Join(" OR ", terms.Select(t => Term(t, alias))) + ")";

    private string List(IEnumerable<string> keys) => string.Join(", ", keys.Order(StringComparer.Ordinal).Select(k => add(k)));

    private string Next() => $"sc{_n++}";

    private string Term(ScopeTerm term, string alias)
    {
        switch (term)
        {
            case OwnerIn o:
                return o.UserIds.Count == 0 ? "1 = 0" : $"{alias}.\"OwnerUserId\" IN ({List(o.UserIds)})";
            case FieldIn f:
            {
                if (f.Keys.Count == 0) return "1 = 0";
                var i = Next();
                return $"EXISTS (SELECT 1 FROM \"Dynamic_RecordIndex\" {i} WHERE {i}.\"RecordId\" = {alias}.\"Id\" AND {i}.\"FieldId\" = {add(f.FieldId)} "
                       + $"AND {i}.\"RefKey\" IN ({List(f.Keys)}))";
            }
            case RefFieldIn r:
            {
                if (r.Keys.Count == 0) return "1 = 0";
                var (i, t, j) = (Next(), Next(), Next());
                return $"EXISTS (SELECT 1 FROM \"Dynamic_RecordIndex\" {i} WHERE {i}.\"RecordId\" = {alias}.\"Id\" AND {i}.\"FieldId\" = {add(r.FieldId)} "
                       + $"AND {i}.\"RefKey\" IN (SELECT CAST({t}.\"Id\" AS TEXT) FROM \"Dynamic_Record\" {t} WHERE {t}.\"ModuleId\" = {add(r.TargetModuleId)} "
                       + $"AND {t}.\"DeleteFlag\" = {dialect.Bool(false)} AND EXISTS (SELECT 1 FROM \"Dynamic_RecordIndex\" {j} WHERE {j}.\"RecordId\" = {t}.\"Id\" "
                       + $"AND {j}.\"FieldId\" = {add(r.TargetFieldId)} AND {j}.\"RefKey\" IN ({List(r.Keys)}))))";
            }
            case ParentIn { AllowDeletedParent: true }:
                throw new NotSupportedException("清單與報表的範圍不接受已刪除的上層");
            case ParentIn p:
            {
                // 上層記錄要屬於預期的表頭模組（#539 修正第三輪）：參照錯指別的模組的記錄時不成立
                var (i, h, m) = (Next(), Next(), Next());
                var inner = Where(p.Parent, h);
                return $"EXISTS (SELECT 1 FROM \"Dynamic_RecordIndex\" {i} WHERE {i}.\"RecordId\" = {alias}.\"Id\" AND {i}.\"FieldId\" = {add(p.LinkFieldId)} "
                       + $"AND {i}.\"RefKey\" IN (SELECT CAST({h}.\"Id\" AS TEXT) FROM \"Dynamic_Record\" {h} WHERE {h}.\"DeleteFlag\" = {dialect.Bool(false)} "
                       + $"AND {h}.\"ModuleId\" IN (SELECT {m}.\"Id\" FROM \"Dynamic_Module\" {m} WHERE {m}.\"Key\" = {add(p.ParentModuleKey)})"
                       + (inner is null ? "" : $" AND {inner}") + "))";
            }
            default:
                throw new NotSupportedException($"範圍條件項 {term.GetType().Name} 沒有 SQL 翻譯");
        }
    }
}
