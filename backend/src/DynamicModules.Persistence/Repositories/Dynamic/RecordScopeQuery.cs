using System.Linq.Expressions;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace DynamicModules.Persistence.Repositories.Dynamic;

/// <summary>
/// 把範圍物件（<see cref="RecordScope"/>）翻成 EF LINQ 述詞（HRM 設計 §8.4），和 raw SQL 的 <c>ScopeSql</c> 同一套語意：
/// 建立者 IN、本筆索引鍵 EXISTS、經參照多一層子查詢、明細經表頭。不認得的條件項型別直接拋錯（fail closed）。
/// </summary>
internal static class RecordScopeQuery
{
    public static IQueryable<Record> WhereInScope(this IQueryable<Record> query, DbContext db, RecordScope scope) =>
        scope.IsAll ? query : query.Where(Predicate(db, scope));

    public static Expression<Func<Record, bool>> Predicate(DbContext db, RecordScope scope)
    {
        var r = Expression.Parameter(typeof(Record), "r");
        Expression body = Expression.Constant(true);
        foreach (var clause in scope.Clauses)
        {
            Expression any = Expression.Constant(false);
            foreach (var term in clause)
            {
                var e = Term(db, term);
                any = Expression.OrElse(any, ReplacingExpressionVisitor.Replace(e.Parameters[0], r, e.Body));
            }
            body = Expression.AndAlso(body, any);
        }
        return Expression.Lambda<Func<Record, bool>>(body, r);
    }

    private static Expression<Func<Record, bool>> Term(DbContext db, ScopeTerm term)
    {
        var index = db.Set<RecordIndex>();
        switch (term)
        {
            case OwnerIn o:
            {
                var ids = o.UserIds.ToArray();
                return r => ids.Contains(r.OwnerUserId);
            }
            case FieldIn f:
            {
                var (fieldId, keys) = (f.FieldId, f.Keys.ToArray());
                return r => index.Any(i => i.RecordId == r.Id && i.FieldId == fieldId && keys.Contains(i.RefKey!));
            }
            case RefFieldIn rf:
            {
                var (fieldId, moduleId, targetFieldId, keys) = (rf.FieldId, rf.TargetModuleId, rf.TargetFieldId, rf.Keys.ToArray());
                var targets = db.Set<Record>()
                    .Where(t => t.ModuleId == moduleId && !t.DeleteFlag
                                && index.Any(j => j.RecordId == t.Id && j.FieldId == targetFieldId && keys.Contains(j.RefKey!)))
                    .Select(t => t.Id.ToString());
                return r => index.Any(i => i.RecordId == r.Id && i.FieldId == fieldId && targets.Contains(i.RefKey!));
            }
            case ParentIn p:
            {
                var (link, parentKey, allowDeleted) = (p.LinkFieldId, p.ParentModuleKey, p.AllowDeletedParent);
                // 上層記錄要屬於預期的表頭模組（#539 修正第三輪）：參照錯指別的模組的記錄時不成立
                var parentModules = db.Set<Module>().Where(m => m.Key == parentKey).Select(m => m.Id);
                var parents = db.Set<Record>().Where(h => (allowDeleted || !h.DeleteFlag) && parentModules.Contains(h.ModuleId))
                    .WhereInScope(db, p.Parent).Select(h => h.Id.ToString());
                return r => index.Any(i => i.RecordId == r.Id && i.FieldId == link && parents.Contains(i.RefKey!));
            }
            default:
                throw new NotSupportedException($"範圍條件項 {term.GetType().Name} 沒有查詢翻譯");
        }
    }
}
