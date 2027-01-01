using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.ReportService.Queries.GetReportCatalog;

/// <summary>停用的選項也列出（Active = false），已存的篩選仍顯示得出來；前端負責標示並禁止新選。</summary>
public record CatalogOption(string Id, string Label, bool Active);

/// <param name="RefIsDetail">參照的是明細列（明細追溯）：一般記錄挑選器與單筆入口都不收明細，設計器只給不必挑值的運算子；已存的條件照常執行。</param>
public record CatalogField(
    long Id, string Label, FieldType Type, bool CanGroup, bool CanSum, bool CanMinMax, bool IsDate, List<CatalogOption>? Options,
    string? RefKind = null, string? RefKey = null, bool RefIsDetail = false);

public record CatalogVia(long FieldId, string Label, string TargetKey, List<CatalogField> Fields);

public record CatalogChild(
    string ModuleKey, string Name, long LinkFieldId, string LinkLabel, bool IsDetail, List<CatalogField> Fields, List<CatalogVia> Via);

/// <summary>MaxDecimals 是量值小數位數的上限（#153），前端的選項照這個值列。</summary>
public record ModuleCatalog(
    List<CatalogField> Fields, List<CatalogVia> Via, List<CatalogChild> Children, int MaxDecimals = FieldRules.MaxScale);

/// <summary>
/// 設計器的欄位目錄：只列觀看者看得到、存檔也不會被 <see cref="Data.ReportRules"/> 拒絕的欄位
/// （非彙總類、帶出欄位不再是參照、參照目標可讀）。
/// </summary>
public class GetReportCatalogHandler(
    IModuleRepository modules, IDynamicAccessGuard guard, RequestLocale requestLocale, Common.Localization.IMessageCatalog messages)
    : IRequestHandler<GetReportCatalogRequest, ServiceResult>
{
    private sealed record Side(Module Module, EffectivePermissions Perms, IReadOnlySet<long> DetailRollups);

    public async Task<ServiceResult> Handle(GetReportCatalogRequest request, CancellationToken ct)
    {
        var main = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (!main.IsReadable() || ModuleRelations.IsDetail(main))
            return ServiceResult.NotFound("模組不存在或不能當報表主模組");
        var access = await guard.AuthorizeAsync(main, PermissionAction.Read, ct);
        if (access.Permissions is not { } perms) return access.Denied!;

        var lc = requestLocale.For(request.Locale);
        var targets = new Dictionary<ReportTargetKey, Side?>();
        var rollupSources = new Dictionary<long, Module?>();
        async Task<Side?> TargetAsync(Field reference)
        {
            var key = ReportTargetKey.Of(reference);
            if (targets.TryGetValue(key, out var cached)) return cached;
            Side? side = null;
            if (await modules.GetByKeyAsync(key.Module, includeChildren: true, ct) is { } m && m.IsReadable()
                // 目標是明細或子表時照根表頭逐層授權（#547），一般參照另外要明細自身的授權（vg1 U4），和 ReportModuleLoader 存檔時的判斷一致
                && await DetailChain.AuthorizedAsync(m, modules, guard, PermissionAction.Read, ct) is { } chain
                && (key.LineTrace || !ModuleRelations.IsDetail(m) ? chain : await WithOwnAsync(chain, m)) is { } target)
                side = new Side(m, target.Perms, await ReportRollups.DetailRollupsAsync(modules, m, rollupSources, ct));
            return targets[key] = side;
        }

        async Task<DetailAccess?> WithOwnAsync(DetailAccess access, Module detail) =>
            (await guard.AuthorizeAsync(detail, PermissionAction.Read, ct)).Permissions is { } own ? access with { Own = own } : null;

        async Task<(List<CatalogField>, List<CatalogVia>)> ListAsync(Side side)
        {
            var fields = new List<CatalogField>();
            var via = new List<CatalogVia>();
            var excluded = ReportFieldEligibility.ExcludedFieldIds(side.Module, side.DetailRollups);
            foreach (var f in Visible(side, excluded))
            {
                if (f.Type != FieldType.Reference) { fields.Add(ToField(f, lc)); continue; }
                if (f.Config.RefTarget is not { } target) continue;
                if (target.Kind == ReferenceTarget.EntityKind)
                {
                    fields.Add(ToField(f, lc));
                    via.Add(new CatalogVia(f.Id, f.LabelI18n.Resolve(lc), target.Key, [EntityTitle(target.Key, lc)]));
                    continue;
                }
                // 目標模組不可讀（或未啟用）時存檔其實允許，但每個值都會是（無權限）、分組只有一組，放進條件還會整張擋下，選了沒有意義，所以直接參照與帶出都不列
                if (await TargetAsync(f) is not { } t) continue;
                fields.Add(ToField(f, lc) with { RefIsDetail = ModuleRelations.IsDetail(t.Module) });
                // 帶出只走一層：目標模組的參照欄位不列
                var targetFields = Visible(t, ReportFieldEligibility.ExcludedFieldIds(t.Module, t.DetailRollups))
                    .Where(x => x.Type != FieldType.Reference).Select(x => ToField(x, lc)).ToList();
                if (targetFields.Count > 0) via.Add(new CatalogVia(f.Id, f.LabelI18n.Resolve(lc), target.Key, targetFields));
            }
            return (fields, via);
        }

        var (mainFields, mainVia) = await ListAsync(new Side(main, perms, await ReportRollups.DetailRollupsAsync(modules, main, rollupSources, ct)));

        var detailKeys = (await modules.ListDetailModulesAsync(main.Key, ct)).Select(x => x.Child.Key).ToHashSet();
        var children = new List<CatalogChild>();
        foreach (var (source, link) in await modules.ListIncomingReferenceFieldsAsync(main.Key, ct))
        {
            var isDetail = detailKeys.Contains(source.Key);
            // 刻意略過：別人的明細透過一般參照指回主模組時不列（與 RelatedTabs 同一套，明細只經表頭呈現）
            if (!source.IsReadable() || (!isDetail && ModuleRelations.IsDetail(source))) continue;
            var child = await modules.GetByKeyAsync(source.Key, includeChildren: true, ct);
            if (child is null) continue;
            // 明細模組走表頭授權，與 ReportModuleLoader 同一套
            var childAccess = isDetail
                ? await guard.AuthorizeDetailAsync(main, child, PermissionAction.Read, ct)
                : await guard.AuthorizeAsync(child, PermissionAction.Read, ct);
            if (childAccess.Permissions is not { } childPerms || !childPerms.CanSee(link)) continue;
            var (fields, via) = await ListAsync(new Side(child, childPerms, await ReportRollups.DetailRollupsAsync(modules, child, rollupSources, ct)));
            children.Add(new CatalogChild(child.Key, child.NameI18n.Resolve(lc), link.Id, link.LabelI18n.Resolve(lc), isDetail, fields, via));
        }
        return ServiceResult.Success(new ModuleCatalog(mainFields, mainVia, children));
    }

    private static IEnumerable<Field> Visible(Side side, IReadOnlySet<long> excluded) =>
        side.Module.Blocks.OrderBy(b => b.Sequence).SelectMany(b => b.Fields.OrderBy(f => f.Sequence))
            .Where(f => f.Status == FieldStatus.Active && side.Perms.CanSee(f) && !excluded.Contains(f.Id));

    /// <summary>
    /// 既有實體目標只有標題可帶，FieldId 固定為 <see cref="ReportRunner.EntityTitleFieldId"/>。
    /// 顯示的是標題，但存的與比對的是鍵，所以標成參照：設計器用記錄挑選器，運算子與條件值都是鍵。
    /// </summary>
    private CatalogField EntityTitle(string entityKey, LocaleContext lc) =>
        new(ReportRunner.EntityTitleFieldId, messages.Get(lc, ReportText.Title), FieldType.Reference, true, false, false, false, null, ReferenceTarget.EntityKind, entityKey);

    internal static CatalogField ToField(Field f, LocaleContext lc) =>
        new(f.Id, f.LabelI18n.Resolve(lc), f.Type, ReportFieldEligibility.CanGroup(f), ReportFieldEligibility.CanSum(f),
            ReportFieldEligibility.CanMinMax(f),
            f.Type is FieldType.Date or FieldType.DateTime || (f.Type == FieldType.Formula && f.Config.ResultType == "date"),
            f.Type is FieldType.Enum or FieldType.MultiEnum
                ? f.Options.OrderBy(o => o.Sequence).Select(o => new CatalogOption($"opt_{o.Id}", o.LabelI18n.Resolve(lc), o.Active)).ToList()
                : null,
            f.Type == FieldType.Reference ? f.Config.RefTarget?.Kind : null,
            f.Type == FieldType.Reference ? f.Config.RefTarget?.Key : null);
}
