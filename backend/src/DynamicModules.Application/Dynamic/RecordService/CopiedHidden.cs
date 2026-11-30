using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>
/// 照原分錄鏡像（沖銷）而呼叫端看不到的欄位（#172）。值不是呼叫端挑的，看「呼叫端能不能選這個值」的檢查對它們不適用：
/// 參照目標的讀取權與資料範圍（<see cref="References.ReferenceValidator.ValidKeysAsync"/>）、選項的可選群組。其他檢查照舊。
/// </summary>
public static class CopiedHidden
{
    /// <returns>這些欄位的 Id，以及放行它們選項可選群組限制的權限（只給值處理用，回應遮罩仍用原本的權限）。</returns>
    public static (IReadOnlySet<long> FieldIds, EffectivePermissions Permissions) Of(
        Module module, EffectivePermissions permissions, IReadOnlySet<string>? copiedAsIs)
    {
        var fields = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => copiedAsIs?.Contains(f.Key) == true && !permissions.CanSee(f)).ToList();
        if (fields.Count == 0) return (new HashSet<long>(), permissions);
        var options = fields.SelectMany(f => f.Options).Select(o => o.Id).ToHashSet();
        return (fields.Select(f => f.Id).ToHashSet(),
            permissions with { UnselectableOptionIds = permissions.UnselectableOptionIds.Where(id => !options.Contains(id)).ToHashSet() });
    }
}
