using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.ReportService;

/// <summary>
/// 一次報表執行對各模組的授權，每個模組只問一次守衛：載入檢查、取數、標題解析、金額位數與前期比較都用這一份，
/// 途中權限被收回時整張照開始時的結果，不會前半照有權、後半照無權算。只在單次執行內使用，不放進 DI。
/// </summary>
/// <param name="ForExport">匯出：模組要同時有讀取與列印匯出權，範圍取交集。沒有列印匯出權就是不能用，不走單據匯出那種只看讀取的退回（T-26）。</param>
public sealed class ReportGrants(IDynamicAccessGuard guard, bool forExport)
{
    private readonly Dictionary<(long Module, long? Parent), (EffectivePermissions? Read, EffectivePermissions? Export)> _known = [];

    /// <summary>這次執行讀得到（匯出時也匯得出）的權限；null＝不能用。</summary>
    public async Task<EffectivePermissions?> ReadableAsync(Module module, Module? parent, CancellationToken ct)
    {
        var (read, export) = await OfAsync(module, parent, ct);
        return !forExport || read is null ? read : export is null ? null : read.Within(export);
    }

    /// <summary>列印匯出那一份權限（<see cref="ReportModuleLoader"/> 判斷能不能匯出）；null＝沒有。</summary>
    public async Task<EffectivePermissions?> ExportAsync(Module module, Module? parent, CancellationToken ct) => (await OfAsync(module, parent, ct)).Export;

    private async Task<(EffectivePermissions? Read, EffectivePermissions? Export)> OfAsync(Module module, Module? parent, CancellationToken ct)
    {
        if (_known.TryGetValue((module.Id, parent?.Id), out var hit)) return hit;
        return _known[(module.Id, parent?.Id)] = forExport ? await guard.AuthorizeReadAndExportAsync(parent, module, ct)
            : ((parent is null ? await guard.AuthorizeAsync(module, PermissionAction.Read, ct)
                : await guard.AuthorizeDetailAsync(parent, module, PermissionAction.Read, ct)).Permissions, null);
    }
}
