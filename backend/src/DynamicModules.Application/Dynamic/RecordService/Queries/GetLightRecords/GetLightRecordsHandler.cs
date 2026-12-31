using DynamicModules.Domain.Authorization;
using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Queries.GetLightRecords;

/// <summary>
/// 模組記錄的輕量查詢（給參照選擇器）：回傳 Id 與 Title，受 Read 權限與資料範圍限制。
/// 帶了來源模組與欄位時，只列符合該欄位目標狀態守衛與上層過濾的記錄；來源指不到、讀不到時整個拒絕，不退回不篩選的清單。
/// 上層過濾沒帶上層值、讀不到上層記錄或設定失效時回空清單（不洩漏上層記錄存不存在）。
/// </summary>
public class GetLightRecordsHandler(
    IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, LookupCandidates candidates)
    : IRequestHandler<GetLightRecordsRequest, ServiceResult>
{
    public const int MaxSize = 50;
    public const int DefaultSize = 20;

    public async Task<ServiceResult> Handle(GetLightRecordsRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (!module.IsWritable() || ModuleRelations.IsDetail(module))
            return ServiceResult.NotFound(RecordMapper.ModuleNotFound);
        var access = await guard.AuthorizeAsync(module, PermissionAction.Read, ct);
        if (access.Permissions is not { } perms) return access.Denied!;
        if (!module.TitleVisibleTo(perms)) return ServiceResult.Forbidden();

        var filters = new List<FieldValueIn>();
        // 呼叫端給的集合只會縮小結果（$self 查表的表單用：值來自畫面上還沒存的明細列）
        var ids = ParseIds(request.Ids);
        var excluded = ParseIds(request.ExcludeIds) ?? [];
        // 空字串也算「有帶」：只要帶了來源參數就一定要指得到
        if (request.SourceModule is not null || request.SourceField is not null)
        {
            var source = await SourceFieldAsync(request.SourceModule, request.SourceField, module, ct);
            if (source.Field is null) return source.Rejected!;
            foreach (var refGuard in source.Field.Config.RefGuard ?? []) filters.Add(AllowedValues(module, refGuard));
            if (source.Field.Config.ParentFilter is not null)
                filters.Add(await ParentValuesAsync(
                    source.Field, source.Module!, source.Header, source.Permissions!, module, request.ParentValue, ct));
            if (source.Field.Config.Lookup?.LimitsTargets() == true)
            {
                var allowed = await LookupAllowedAsync(
                    source.Field, source.Module!, source.Header, source.Permissions!, request.ParentValue, ct);
                if (allowed is { Except: true }) excluded.UnionWith(allowed.Ids);
                else if (allowed is not null) ids = ids is null ? [.. allowed.Ids] : [.. ids.Intersect(allowed.Ids)];
                excluded.UnionWith(await candidates.InactiveIdsAsync(source.Field, ct));
            }
        }

        var page = Math.Max(request.Page, 1);
        var size = request.Size <= 0 ? DefaultSize : Math.Min(request.Size, MaxSize);
        var keyword = string.IsNullOrWhiteSpace(request.Keyword) ? null : request.Keyword.Trim();
        var (items, total) = await records.QueryLightAsync(module.Id, keyword, perms.HeaderScope(module), page, size, ct, filters, ids, excluded);
        return ServiceResult.Success(new LightPage(items.Select(i => new LightItem(i.Id.ToString(), i.Title)).ToList(), total));
    }

    /// <summary>
    /// 挑選器只帶得到一個上層值：填進查表條件引用的第一個欄位（本模組或表頭）。$self 查表的列在畫面上，伺服器不算集合。
    /// </summary>
    private async Task<LookupAllowed?> LookupAllowedAsync(
        Field field, Module source, Module? header, EffectivePermissions sourcePermissions, string? parentValue, CancellationToken ct)
    {
        var lookup = field.Config.Lookup!;
        if (lookup.Match.Any(m => m.EqSpecial is not null) || string.IsNullOrEmpty(parentValue)
            || lookup.Match.FirstOrDefault(m => m.EqFieldId is not null) is not { } first) return null;
        // 條件值是呼叫端給的，候選卻以系統身分取：和上層過濾同一個判準，否則可以拿讀不到的記錄探查它的關聯
        if (!await MayMatchAsync(first.EqParent ? header : source, first.EqFieldId!.Value,
                first.EqParent ? null : sourcePermissions, parentValue, ct))
            return new LookupAllowed(new HashSet<long>(), false, null);
        var values = new Dictionary<string, JsonElement?>
        {
            [LookupReader.KeyOfField(first.EqFieldId!.Value)] = JsonSerializer.SerializeToElement(parentValue)
        };
        return await candidates.AllowedIdsAsync(source, field, values, first.EqParent ? values : null, null, null, ct);
    }

    /// <summary>呼叫端看得到條件欄位；它是模組參照時，值要是讀得到的記錄。permissions 為 null 表示用持有模組（表頭）自己的讀取權。</summary>
    private async Task<bool> MayMatchAsync(
        Module? holder, long fieldId, EffectivePermissions? permissions, string value, CancellationToken ct)
    {
        var field = holder?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId && f.Status == FieldStatus.Active);
        if (field is null) return false;
        permissions ??= (await guard.AuthorizeAsync(holder!, PermissionAction.Read, ct)).Permissions;
        if (permissions is null || !permissions.CanSee(field)) return false;
        if (field.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } target) return true;
        return await ReadableTargetAsync(target.Key, value, ct) is not null;
    }

    /// <summary>值指得到目標模組裡呼叫端讀取範圍內的記錄時回它的 id。</summary>
    private async Task<long?> ReadableTargetAsync(string moduleKey, string value, CancellationToken ct)
    {
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return null;
        var module = await modules.GetByKeyAsync(moduleKey, includeChildren: true, ct);
        if (module is null || !module.IsReadable()) return null;
        // 目標是明細或子表時照根表頭授權，逐層連回未刪除的根表頭（#547）
        if (await DetailChain.AuthorizedAsync(module, modules, guard, PermissionAction.Read, ct) is not { } access) return null;
        return (await records.ListVisibleIdsAsync(module.Id, [id], access.Rows, ct)).Contains(id) ? id : null;
    }

    private static HashSet<long>? ParseIds(string? text) => text is null
        ? null
        : text.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .Where(id => id > 0).ToHashSet();

    /// <summary>
    /// 來源欄位要存在、啟用、呼叫端看得到，而且參照的就是這次查的模組；呼叫端要讀得到來源模組（明細模組看表頭的授權）。
    /// </summary>
    private async Task<(Field? Field, Module? Module, Module? Header, EffectivePermissions? Permissions, ServiceResult? Rejected)> SourceFieldAsync(
        string? moduleKey, string? fieldKey, Module target, CancellationToken ct)
    {
        var notFound = ((Field?)null, (Module?)null, (Module?)null, (EffectivePermissions?)null, ServiceResult.NotFound(RecordMapper.ModuleNotFound));
        if (string.IsNullOrEmpty(moduleKey) || string.IsNullOrEmpty(fieldKey)) return notFound;
        var source = await modules.GetByKeyAsync(moduleKey, includeChildren: true, ct);
        if (source is null || !source.IsReadable()) return notFound;

        AccessResult access;
        Module? parent = null;
        if (ModuleRelations.ParentKeyOf(source) is { } parentKey)
        {
            parent = await modules.GetByKeyAsync(parentKey, includeChildren: true, ct);
            if (parent is null || !parent.IsReadable()) return notFound;
            access = await guard.AuthorizeDetailAsync(parent, source, PermissionAction.Read, ct);
        }
        else access = await guard.AuthorizeAsync(source, PermissionAction.Read, ct);
        if (access.Permissions is not { } perms) return (null, null, null, null, access.Denied);

        var field = source.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Key == fieldKey);
        return field is { Type: FieldType.Reference, Status: FieldStatus.Active, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } refTarget }
               && refTarget.Key == target.Key && perms.CanSee(field)
            ? (field, source, parent, perms, null)
            : notFound;
    }

    /// <summary>
    /// 候選要「比對欄位的值＝上層值」。呼叫端要看得到上層欄位（表頭欄位看表頭的權限），上層值要指得到、呼叫端讀得到的記錄；
    /// 其他情況回空的允許值（一筆都不列）。
    /// </summary>
    private async Task<FieldValueIn> ParentValuesAsync(
        Field field, Module source, Module? header, EffectivePermissions sourcePermissions, Module target, string? parentValue,
        CancellationToken ct)
    {
        var none = new FieldValueIn("", []);
        if (ParentFilterRules.Resolve(field.Config, source, header, target) is not var (parentField, matching)
            || string.IsNullOrEmpty(parentValue)) return none;
        var holder = field.Config.ParentFilter!.OnHeader
            ? (await guard.AuthorizeAsync(header!, PermissionAction.Read, ct)).Permissions
            : sourcePermissions;
        if (holder is null || !holder.CanSee(parentField)) return none;

        return await ReadableTargetAsync(parentField.Config.RefTarget!.Key, parentValue, ct) is { } id
            ? new FieldValueIn(matching.Key, [id.ToString(CultureInfo.InvariantCulture)])
            : none;
    }

    /// <summary>和存檔驗證（ReferenceValidator）同一個判準：守衛欄位已不存在或停用時一筆都不給。</summary>
    private static FieldValueIn AllowedValues(Module target, RefGuardConfig refGuard)
    {
        var status = target.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == refGuard.FieldId && f.Status == FieldStatus.Active);
        if (status is null) return new FieldValueIn("", []);
        // 布林欄位的 JSON 文字在 SQLite 是 1／0、PostgreSQL 是 true／false；沒有值視同否
        return refGuard.Eq is { } eq
            ? new FieldValueIn(status.Key, eq ? ["true", "1"] : ["false", "0"], IncludeMissing: !eq)
            : new FieldValueIn(status.Key, refGuard.OptionIds.Select(o => $"opt_{o}").ToList());
    }
}
