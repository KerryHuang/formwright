using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Queries.PreviewRow;

/// <summary>以存檔用的同一組元件、同一個順序試算（s2g1 決策 P-09）；權限照表頭的讀取權加上本模組的新增或修改。</summary>
public class PreviewRowHandler(
    IModuleRepository modules, IRecordRepository records, FieldTypeRegistry registry, IBusinessTime time, IDynamicAccessGuard guard,
    ReferenceValidator refs, ReferenceFill fill, DefaultChainFill chainFill, LookupFill lookupFill, FromUserFill fromUser, PerUnitPrice perUnit,
    ScaleFromResolver scales, ReferenceResolver resolver, WorkCalendarService.FormulaEnvSource envs, LinePickStep linePick)
    : IRequestHandler<PreviewRowRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(PreviewRowRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (!module.IsReadable()) return ServiceResult.NotFound(RecordMapper.ModuleNotFound);
        var parentKey = ModuleRelations.ParentKeyOf(module);
        var header = parentKey is null ? module : await modules.GetByKeyAsync(parentKey, includeChildren: true, ct);
        if (!header.IsReadable()) return ServiceResult.NotFound(RecordMapper.ModuleNotFound);
        // 子表（s2g5 D-113）：上層也是明細時，讀取權、動作與資料範圍一律看最上層表頭；找不到或還是明細就不放行（fail closed）
        var parentDetailKey = ModuleRelations.ParentKeyOf(header);
        var directParent = header;
        if (parentDetailKey is not null)
        {
            if (await modules.GetByKeyAsync(parentDetailKey, includeChildren: true, ct) is not { } root || !root.IsReadable()
                || ModuleRelations.IsDetail(root)) return ServiceResult.Forbidden();
            header = root;
        }

        var read = await guard.AuthorizeAsync(header, PermissionAction.Read, ct);
        if (read.Permissions is not { } headerPerms) return read.Denied!;
        var action = request.RecordId is null ? PermissionAction.Add : PermissionAction.Edit;
        var access = parentKey is null ? await guard.AuthorizeAsync(module, action, ct) : await guard.AuthorizeDetailAsync(header, module, action, ct);
        if (access.Permissions is not { } perms) return access.Denied!;
        IReadOnlyDictionary<string, JsonElement?>? saved = null;   // 已存的列在資料庫裡的值
        if (request.RecordId is { } rowId && !await InScopeAsync(rowId)) return ServiceResult.NotFound(RecordMapper.RecordNotFound);

        var detailKey = ModuleRelations.DetailFieldOf(module)?.Key;
        var input = (request.Values ?? []).Where(kv => kv.Key != detailKey).ToDictionary(kv => kv.Key, kv => kv.Value);
        var previous = request.Previous;
        var headerValues = parentKey is null ? null : request.HeaderValues ?? [];
        var userIds = await modules.ListUserIdsAsync(ct);
        var writable = RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, time.Today);
        RecordValueProcessor.DropUnwritable(module, input, perms, writable, new HashSet<string>(parentKey is null ? [] : [detailKey!]));
        // 可手選追溯的推得（s3c5 走查必修 B）：和存檔同一個步驟，畫面才拿得到推得的欄位跑驗證；挑選不符或凍結時試算不推得、不報錯（存檔時由後端擋）。
        // 有沒有改挑只和資料庫的保存值比，請求自己帶來的先前值不算數；看不到挑選條件就停在這裡回 403（vg1 設計 §7.3）
        var picked = await linePick.ApplyAsync(module, request.RecordId, input, saved, null, mirror: false, writable, ct,
            headerValues is null ? null : () => Task.FromResult<IReadOnlyDictionary<string, JsonElement?>>(headerValues), perms.CanSee);
        if (picked.Denied) return picked.Result!;
        var derived = picked.Error is null ? picked.SystemKeys.ToHashSet() : new HashSet<string>();
        // 來源欄位操作者讀不到的推得值不回、不進公式（複審必修 3）：還原成送來前的狀態（保存值或沒有值）
        foreach (var key in await linePick.UnreadableDerivedAsync(module, derived, ct))
        {
            derived.Remove(key);
            input.Remove(key);
        }
        var validRefKeys = await refs.ValidKeysAsync(module, input, previous, ct, picked.Error is null ? picked.DerivedReferenceIds : null);
        var manualKeys = RecordValueProcessor.ManualKeysOf(module, input, writable, request.ManualKeys);

        var system = new HashSet<string>(derived);
        system.UnionWith(await fill.ApplyAsync(module, input, previous, validRefKeys, writable, ct, manualKeys, parentValues: headerValues));
        var refFilled = system.Except(derived).ToHashSet();
        var chainDefaults = new Dictionary<string, JsonElement?>();
        system.UnionWith(await chainFill.ApplyAsync(module, input, previous, validRefKeys, headerValues, new HashSet<long>(), writable, ct, chainDefaults, manualKeys));
        // 帶入使用者的部門：和存檔同一個時點（查表帶值之後，查表不寫 fromUser 欄位，HRM 設計 §7.4 第 17 條）。
        // 手改 follow 欄位的錯誤由存檔回報，試算只是不帶出那一欄
        var noLookup = FromUserFields.TargetKeys(module);
        var beforeLookup = FromUserFields.FeedsLookup(module) ? new Dictionary<string, JsonElement?>(input) : null;
        var looked = await lookupFill.ApplyAsync(module, input, previous, headerValues, request.RecordId, noLookup, writable, ct, manualKeys);
        var fromUserResult = await fromUser.ApplyAsync(module, input, previous, validRefKeys, perms.Frozen, ct);
        system.UnionWith(fromUserResult.SystemKeys);
        if (beforeLookup is not null && fromUserResult.SystemKeys.Count > 0)
        {
            // 第一次查表的結果連同系統帶值標記一起丟掉，只留補跑實際寫入的；不然 patch 會把沒重算的欄位回成 null（清空）（複審 r5 必修 1）
            FromUserFields.ResetForRefill(input, beforeLookup, fromUserResult.SystemKeys);
            looked = await lookupFill.ApplyAsync(module, input, previous, headerValues, request.RecordId, noLookup, writable, ct, manualKeys);
        }
        system.UnionWith(looked);
        system.UnionWith(await perUnit.ApplyAsync(module, input, previous, headerValues, request.RecordId, refFilled, chainDefaults, writable, ct, manual: manualKeys));

        var merged = previous is null ? new Dictionary<string, JsonElement?>() : new Dictionary<string, JsonElement?>(previous);
        foreach (var (key, value) in input) merged[key] = value;
        // 明細公式引用表頭（s3c K-03）：試算用畫面送來的表頭值；存檔時由伺服器用表頭這次存檔後的值重算
        var formulaEnv = (await envs.ForAsync(module, ct)) with { Parent = headerValues is null ? null : new FormulaParent(directParent, headerValues) };
        RecordValueProcessor.ApplyFormulas(module, merged, formulaEnv, perms.Frozen,
            scaleOverrides: await scales.FormulaOverridesAsync(module, merged, headerValues, ct));

        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active && perms.CanSee(f)).ToList();
        var patch = new Dictionary<string, JsonElement?>();
        var effective = new Dictionary<string, int>();
        foreach (var field in fields)
        {
            if (field.Type == FieldType.Formula) patch[field.Key] = merged.GetValueOrDefault(field.Key);
            else if (system.Contains(field.Key)) patch[field.Key] = input.GetValueOrDefault(field.Key);
            if (await scales.ResolveAsync(module, field, merged, headerValues, ct) is { } resolved) effective[field.Key] = resolved.Scale;
        }

        var shown = new Record { ModuleId = module.Id, ValuesJson = RecordValueProcessor.Serialize(patch.Where(kv => kv.Value is not null).ToDictionary()) };
        var references = (await resolver.ResolveAsync(module, perms, [shown], ct)).GetValueOrDefault(shown.Id) ?? [];
        return ServiceResult.Success(new RowPreviewResponse(patch, effective, references));

        // 已存的列：要屬於本模組，而且表頭記錄在讀取範圍內
        async Task<bool> InScopeAsync(long id)
        {
            if (await records.GetAsync(id, ct) is not { DeleteFlag: false } row || row.ModuleId != module.Id) return false;
            saved = RecordValueProcessor.Parse(row.ValuesJson);
            if (parentKey is not null)
            {
                // 子表列先找到所屬明細列，再找到根表頭的記錄；資料範圍看根表頭記錄
                var levels = parentDetailKey is null ? new[] { module } : new[] { module, directParent };
                foreach (var level in levels)
                {
                    var link = RecordValueProcessor.Parse(row.ValuesJson).GetValueOrDefault(ModuleRelations.DetailFieldOf(level)!.Key);
                    if (!long.TryParse(Domain.Lookups.LookupMatch.KeyOf(link), NumberStyles.None, CultureInfo.InvariantCulture, out var ownerId)
                        || await records.GetAsync(ownerId, ct) is not { DeleteFlag: false } owner) return false;
                    row = owner;
                }
            }
            return await records.InScopeAsync(headerPerms, row, ct);
        }
    }
}
