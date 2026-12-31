using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.TraceService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 讀者看不看得到一個轉換已轉量的全部來源（ac2r 第二輪審查）：目標單據（含欄位與全部資料範圍）、履約欄位、其他履約來源。
/// 履約來源的適用條件只決定鎖不鎖人工基準量、不影響合計，不必看。
/// 已轉量是系統身分算的完整數字，清單依它少列幾列，就等於告訴讀者那些來源的內容；任一來源看不到或讀不到定義都回 false（fail closed），呼叫端不過濾。
/// </summary>
public sealed class ConversionSourcesVisibility(IDynamicAccessGuard guard, IModuleRepository modules, FulfillsOffset fulfills)
{
    public async Task<bool> AllVisibleAsync(Conversion conversion, Module targetLine, Module sourceLine, EffectivePermissions sourcePerms, CancellationToken ct)
    {
        if (conversion.Definition.Lines is not { } lines) return false;
        if (lines.FulfillsFieldId is { } fulfillsId && !Sees(sourceLine, sourcePerms, fulfillsId)) return false;
        if (!await SeesRowsAsync(targetLine, [lines.Quantity.To, lines.SourceLineFieldId], conversion.TargetModuleId, ct)) return false;
        foreach (var other in await fulfills.OtherSourcesAsync(conversion, ct))
            if (await modules.GetByIdAsync(other.SourceModuleId, includeChildren: true, ct) is not { } source
                || !await SeesRowsAsync(source, [other.SumFieldId, other.TraceFieldId], other.StateModuleId, ct)) return false;
        return true;
    }

    /// <summary>
    /// 讀得到 <paramref name="module"/>（含上到根表頭的每一層）的全部資料、看得到 <paramref name="fieldIds"/>；
    /// <paramref name="stateModuleId"/> 有狀態流程時（取消的不算佔量）也要看得到它的狀態欄位。
    /// </summary>
    private async Task<bool> SeesRowsAsync(Module module, IReadOnlyList<long> fieldIds, long stateModuleId, CancellationToken ct)
    {
        if (await DetailChain.OfAsync(module, key => modules.GetByKeyAsync(key, includeChildren: true, ct)) is not { } chain
            || await chain.AuthorizeAsync(
                async m => (await guard.AuthorizeAsync(m, PermissionAction.Read, ct)).Permissions,
                async (parent, m) => (await guard.AuthorizeDetailAsync(parent, m, PermissionAction.Read, ct)).Permissions) is not { } layers
            || !DetailChain.Combined(layers).IsAll
            || !fieldIds.All(id => Sees(module, layers[^1], id))) return false;
        var at = chain.Layers.ToList().FindIndex(m => m.Id == stateModuleId);
        return at >= 0 && (chain.Layers[at].Workflow is not { } wf || Sees(chain.Layers[at], layers[at], wf.StatusFieldId));
    }

    private static bool Sees(Module module, EffectivePermissions perms, long fieldId) =>
        module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId) is { } field && perms.CanSee(field);
}
