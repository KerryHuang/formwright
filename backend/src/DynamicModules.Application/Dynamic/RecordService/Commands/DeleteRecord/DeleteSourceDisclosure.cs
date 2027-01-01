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
/// 同一個請求內依模組快取權限。
/// </summary>
public sealed class DeleteSourceDisclosure(IModuleRepository modules, IRecordGate gate)
{
    private readonly Dictionary<long, IModuleView?> _byModule = [];

    public async Task<bool> VisibleAsync(Record source, Field field, CancellationToken ct)
    {
        if (!_byModule.TryGetValue(source.ModuleId, out var view))
            _byModule[source.ModuleId] = view = await modules.GetByIdAsync(source.ModuleId, includeChildren: true, ct) is { } module ? await gate.OpenAsync(module, ct) : null;
        // 停用的參照欄位一樣算引用（EntityReferenceGuard），所以看欄位權限，不看是不是啟用中
        return view is ModuleView seen && seen.Perms.CanSee(field)
            && (view is { Unrestricted: true, Parent: null } || (await view.OwnRows.InScopeIdsAsync([source.Id], ct)).Contains(source.Id));
    }

    public async Task<bool> AllVisibleAsync(IEnumerable<(Record Record, Field Field)> affected, CancellationToken ct)
    {
        foreach (var (source, field) in affected)
            if (!await VisibleAsync(source, field, ct)) return false;
        return true;
    }
}
