using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;

/// <summary>
/// 刪除影響的揭露判斷（mcp2b 審查 R3、複審 N1、N2）：刪除規劃器跨所有來源查詢（含未啟用模組）只供完整性檢查，
/// 要對使用者說出某筆來源（模組、欄位、筆數、欄位標籤）之前，先確認他看得到：
/// <list type="number">
/// <item>來源模組可讀（Active 或 Closed）；明細與子表另要逐層連回可讀、未刪除的根表頭。guard 有權限不能代替模組可讀。</item>
/// <item>有來源模組的讀取權（明細照表頭授權），讀不到權限輸入當成看不到（fail closed）。</item>
/// <item>來源記錄在資料範圍內、命中的參照欄位看得到（含群組隱藏；MCP 通道另含「不提供給 AI」與依賴它的欄位）。</item>
/// </list>
/// 一批一起判斷：每個來源模組授權一次、範圍查一次，次數不隨來源筆數成長。不跨呼叫留結果，換操作者或換通道都重新判斷。
/// </summary>
public sealed class DeleteSourceDisclosure(IModuleRepository modules, IRecordGate gate)
{
    /// <summary><paramref name="affected"/> 裡使用者看得到的（記錄 id、欄位 id）。</summary>
    public async Task<IReadOnlySet<(long RecordId, long FieldId)>> VisibleAsync(IReadOnlyCollection<(Record Record, Field Field)> affected, CancellationToken ct)
    {
        var result = new HashSet<(long, long)>();
        foreach (var group in affected.GroupBy(a => a.Record.ModuleId))
        {
            if (await modules.GetByIdAsync(group.Key, includeChildren: true, ct) is not { } module || await gate.OpenAsync(module, ct) is not ModuleView view) continue;
            // 停用的參照欄位一樣算引用（EntityReferenceGuard），所以看欄位權限，不看是不是啟用中
            var shown = group.Where(a => view.Perms.CanSee(a.Field)).Select(a => (RecordId: a.Record.Id, FieldId: a.Field.Id)).ToHashSet();
            if (shown.Count == 0) continue;
            var inScope = view is { Unrestricted: true, Parent: null } ? null
                : await view.OwnRows.InScopeIdsAsync(shown.Select(a => a.RecordId).Distinct().ToList(), ct);
            result.UnionWith(shown.Where(a => inScope?.Contains(a.RecordId) != false));
        }
        return result;
    }

    public async Task<bool> AllVisibleAsync(IEnumerable<(Record Record, Field Field)> affected, CancellationToken ct)
    {
        var all = affected.ToList();
        var visible = await VisibleAsync(all, ct);
        return all.All(a => visible.Contains((a.Record.Id, a.Field.Id)));
    }
}
