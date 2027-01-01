using DynamicModules.Domain.Authorization;
using System.Net;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.Display;
using DynamicModules.Application.Dynamic.PermissionService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.PrintService;

/// <summary>
/// 列印：先驗權限（模組可讀、PrintExport、資料範圍），再由後端算值——只放使用者有效權限看得到的啟用欄位，
/// 其餘（停用、被隱藏、已刪除、範本寫錯的）一律輸出空字串。範本在存檔與列印時各淨化一次，值全部跳脫。
/// Closed 模組可以列印（資料唯讀不影響讀取）。
/// </summary>
public class PrintRecordHandler(
    IModuleRepository modules, IRecordGate gate, IPrintTemplateRepository templates, IDynamicAccessGuard guard,
    ReferenceResolver resolver, IPermissionRepository permissions, IBusinessTime time, ApprovalService.ApprovalReadGrant grant,
    PolicyService.CachedSystemPolicy policy, RequestLocale requestLocale, Common.Localization.IMessageCatalog messages, ScaleFromResolver scaleFrom,
    ISystemSettingRepository settings, PlanService.PlanOutputText planOutputs)
    : IRequestHandler<PrintRecordRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(PrintRecordRequest request, CancellationToken ct)
    {
        if (await gate.LocateAsync(request.RecordId, ct) is not { } located) return RecordReadGate.NotFound();
        var module = located.Module;
        // Read 與 PrintExport 缺一不可（被撤銷 Read 就不能靠列印取得資料）；兩者的資料範圍可能不同（共用主檔逐動作範圍），要同時符合
        var (normal, seen, relaxed, denied) = await NormalPathAsync(located, ct);
        var granted = normal is null;
        if (granted)
        {
            // 簽核人的臨時讀取（簽核設計 §10.1）：這一筆 open 待簽的可動作者，以臨時讀取的權限輸出；都不成立回一般路徑的拒絕
            if (await grant.ForRecordAsync(module, located.SourceRow, ct) is not { } g) return denied!;
            // 臨時讀取只輸出授權成立時的版本（#539 修正第一輪）：授權判斷之後版本變了就當讀不到
            if (await gate.With(module, g).SameVersionAsync(located, ct) is not { } current) return RecordReadGate.NotFound();
            (normal, seen) = (g, current);
        }
        // 一般路徑輸出範圍判斷那一次查詢讀到的值（#539）
        var (effective, header) = (normal!, seen!);
        var record = header.SourceRow;

        var template = await templates.GetAsync(module.Id, request.TemplateKey, ct);
        if (template is not { Active: true }) return ServiceResult.NotFound(PrintTemplateRules.NotFound);

        var lc = requestLocale.For(request.Locale);
        var locale = lc.Locale;
        var display = policy.Display(locale, messages);
        var body = PrintTemplateSanitizer.Sanitize(template.Body);
        // 舊資料或繞過儲存驗證寫入的範本：迴圈標記跨標籤會在展開後拼出未淨化的標籤，直接拒絕
        if (PrintTemplateEngine.HasLoopMarkerInsideTag(body))
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["body"] = [PrintTemplateEngine.LoopMarkerInTagMessage] });
        var placeholders = PrintTemplateEngine.Placeholders(body);
        var userNames = (await permissions.ListUsersAsync(ct)).ToDictionary(u => u.UserId, u => u.DisplayName);

        // 參照標題同樣不能超出列印匯出的範圍（vg1 U4）。簽核臨時讀取只放行待簽的這一筆，它參照的其他記錄一樣照列印匯出的範圍
        Task<IReadOnlyDictionary<long, Dictionary<string, ReferenceInfo>>> ReferencesAsync(IModuleView view, IReadOnlyList<VisibleRecord> of) =>
            resolver.ResolveAsync(view, of, ct, forExport: true);
        var refs = await ReferencesAsync(header.View, [header]);
        var headerValues = PlanService.PlanOutputText.Visible(new(header.VisibleValues), module, effective,
            (await planOutputs.ForAsync(header.View, [header], forExport: true, ct, lc)).GetValueOrDefault(record.Id));
        var visible = VisibleFields(module, effective);
        var headerScales = await ScalesAsync(module, visible, header, null, ct);
        var titleVisible = module.TitleFieldId is not null && module.TitleFieldIds().All(id => visible.Values.Any(f => f.Id == id));

        // 公司名稱照一般值跳脫；Logo 先放隨機記號，最後一次淨化之後才換成 img（PlaceTrusted）
        var siteName = await MailService.SiteName.ReadAsync(settings, ct);
        var brand = await BrandService.BrandSettings.ReadAsync(settings, ct);
        var logoMarker = "fwlogo" + Guid.NewGuid().ToString("N");

        string? Header(string key) => key switch
        {
            "_logo" => brand is { HasLogoLight: true } ? logoMarker : "",
            "_siteName" => siteName,
            "_title" => titleVisible ? header.Title ?? "" : "",
            "_printedAt" => time.Now.ToString("yyyy-MM-dd HH:mm"),
            _ => ValueOf(visible, key, headerValues, refs.GetValueOrDefault(record.Id), display, userNames, headerScales),
        };

        // 明細列因表頭當下不在範圍內被排除時記在這裡，表頭之後移回範圍也不輸出不完整的文件（#539 修正第三輪）
        var loss = new ScopeLoss();
        // 明細與子表（s2g5 C-05）：子表的讀取權與欄位可見性取自最上層表頭（同 AuthorizeDetailAsync）；看不到的子表、讀不到權限的一律不輸出
        async Task<(Module Module, EffectivePermissions Perms, Dictionary<string, Field> Visible)?> LoopModuleAsync(Module holder, string key)
        {
            var child = (await DetailWriter.ReadableDetailModulesAsync(modules, holder, ct)).FirstOrDefault(c => c.Key == key);
            if (child is null) return null;
            var childPerms = granted
                ? await grant.ForDetailAsync(module, child, ct)
                : (await guard.AuthorizeDetailAsync(holder, child, PermissionAction.Read, ct)).Permissions;
            return childPerms is null ? null : (child, childPerms, VisibleFields(child, childPerms));
        }
        // 明細列只採「範圍經明細欄位回到表頭」那一次查詢讀到的（#539 修正第一輪）：一般路徑是表頭的 Read∩PrintExport 範圍，
        // 子表再經上一層明細列；臨時讀取的範圍是全部
        async Task<ILookup<long, PrintRow>> RowsAsync((Module Module, EffectivePermissions Perms, Dictionary<string, Field> Visible) loop,
            IReadOnlyList<long> holderIds, Dictionary<string, (Module Module, EffectivePermissions Perms, Dictionary<string, Field> Visible)> nested,
            IModuleView holder)
        {
            if (holderIds.Count == 0) return Enumerable.Empty<PrintRow>().ToLookup(_ => 0L);
            var view = holder.Child(loop.Module, loop.Perms);
            // 同一層所有上層列的明細一次讀完（#639）：逐列讀的話，查詢次數跟著明細列數增加
            var found = await view.ByParentsAsync(holderIds, ct);
            loss.Note(found.AnyOutside);
            var rows = found.Rows.Select(x => x.Row).ToList();
            var rowRefs = await ReferencesAsync(view, rows);
            var composed = await planOutputs.ForAsync(view, rows, forExport: true, ct, lc);
            var scales = await scaleFrom.FieldScalesAsync(loop.Module, loop.Visible.Values.Where(f => f.Config.ScaleFrom is not null).ToList(),
                rows.Select(r => new References.ScaleFromResolver.AmountRow(r.ScaleInputs(loop.Module), header.ScaleInputs(loop.Module), r.VisibleValues)).ToList(), ct);
            var children = new Dictionary<string, ILookup<long, PrintRow>>(StringComparer.Ordinal);
            var rowIds = rows.Select(r => r.Id).ToList();
            foreach (var (key, sub) in nested) children[key] = await RowsAsync(sub, rowIds, [], view);
            return rows.Select((r, i) =>
            {
                var values = PlanService.PlanOutputText.Visible(new(r.VisibleValues), loop.Module, loop.Perms, composed.GetValueOrDefault(r.Id));
                var shown = rowRefs.GetValueOrDefault(r.Id);
                var rowScales = scales[i];
                // 公司名稱與 Logo 是全站的值，放在迴圈裡每一列都一樣
                var row = new PrintRow(key => key is "_logo" or "_siteName" ? Header(key) : ValueOf(loop.Visible, key, values, shown, display, userNames, rowScales),
                    key => children.TryGetValue(key, out var below) ? below[r.Id].ToList() : []);
                return (found.Rows[i].ParentId, Row: row);
            }).ToLookup(x => x.ParentId, x => x.Row);
        }

        var loops = new Dictionary<string, IReadOnlyList<PrintRow>>(StringComparer.Ordinal);
        foreach (var moduleKey in placeholders.Loops.Keys.Where(k => !placeholders.Parents.ContainsKey(k)))
        {
            if (await LoopModuleAsync(module, moduleKey) is not { } line) continue;
            var nested = new Dictionary<string, (Module Module, EffectivePermissions Perms, Dictionary<string, Field> Visible)>(StringComparer.Ordinal);
            foreach (var subKey in placeholders.Parents.Where(x => x.Value == moduleKey).Select(x => x.Key))
                if (await LoopModuleAsync(line.Module, subKey) is { } sub) nested[subKey] = sub;
            loops[moduleKey] = (await RowsAsync(line, [record.Id], nested, header.View))[record.Id].ToList();
        }

        // 以最終輸出為準：展開後再淨化一次（縱深防禦，即使展開拼出了奇怪的結構也只會輸出白名單內的東西）
        var html = PrintTemplateSanitizer.Sanitize(PrintTemplateEngine.RenderRows(body, Header, key => loops.GetValueOrDefault(key) ?? []));
        var logo = brand is { HasLogoLight: true } ? PrintDocument.LogoImage(brand.Version, siteName) : null;
        if (logo is not null) html = PrintTemplateEngine.PlaceTrusted(html, logoMarker, logo);
        var hasLogo = logo is not null && html.Contains(logo, StringComparison.Ordinal);
        // 明細迴圈都讀完之後再確認一次（#539 修正第二輪，同單筆讀取）：不成立就不輸出已組好的文件、當讀不到
        if (granted ? await grant.ForRecordAsync(module, record, ct) is null : relaxed && !await grant.StillOpenActorAsync(record, ct))
            return RecordReadGate.NotFound();
        if (loss.Lost || !await header.View.StillReadableAsync(header, granted || relaxed, ct)) return RecordReadGate.NotFound();
        var title = WebUtility.HtmlEncode(template.NameI18n.Resolve(lc));
        return ServiceResult.Success(new PrintedDocument(PrintDocument.Wrap(title, html, locale, hasLogo), PrintDocument.HeaderCsp(hasLogo)));
    }

    /// <summary>一般路徑：通過時回權限與範圍判斷那一次查詢讀到的記錄（#539），以及彙總有沒有因可動作者放寬（#171，輸出後要再確認依據）。</summary>
    private async Task<(EffectivePermissions? Permissions, VisibleRecord? Seen, bool Relaxed, ServiceResult? Denied)> NormalPathAsync(LocatedRecord located, CancellationToken ct)
    {
        var (module, record) = (located.Module, located.SourceRow);
        // 沒有 Read 或範圍外：看不到這筆，和不存在相同（#15）；看得到但沒有列印權限才回 403
        var readPerms = (await guard.AuthorizeAsync(module, PermissionAction.Read, ct)).Permissions;
        if (readPerms is null || !await gate.With(module, readPerms).InScopeAsync(located, ct)) return (null, null, false, RecordReadGate.NotFound());
        var printAccess = await guard.AuthorizeAsync(module, PermissionAction.PrintExport, ct);
        if (printAccess.Permissions is not { } printPerms) return (null, null, false, printAccess.Denied!);
        // 可動作者的彙總照臨時讀取的來源檢查（#171）；兩個動作各自放寬後再取交集，列印軸的金額權限照舊
        var (readWide, printWide) = (await grant.WithRollupsAsync(module, record, readPerms, PermissionAction.Read, ct),
            await grant.WithRollupsAsync(module, record, printPerms, PermissionAction.PrintExport, ct));
        var perms = readWide.Within(printWide);
        var relaxed = !ReferenceEquals(readWide, readPerms) || !ReferenceEquals(printWide, printPerms);
        return await gate.With(module, perms).ReadAsync(located, ct) is { } seen
            ? (perms, seen, relaxed, null)
            : (null, null, false, ServiceResult.NotFound(RecordMapper.RecordNotFound));
    }

    private static Dictionary<string, Field> VisibleFields(Module module, EffectivePermissions perms) =>
        module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active && perms.CanShow(f)).ToDictionary(f => f.Key);

    /// <summary>金額欄位的位數來源（ScaleFrom，例如單據幣別的金額位數）：解析不到的欄位沿用欄位自己的位數。</summary>
    private async Task<Dictionary<string, int>?> ScalesAsync(
        Module module, Dictionary<string, Field> visible, VisibleRecord row, VisibleRecord? header, CancellationToken ct)
    {
        Dictionary<string, int>? result = null;
        var (rowInputs, headerInputs) = (row.ScaleInputs(module), header?.ScaleInputs(module));
        foreach (var field in visible.Values.Where(f => f.Config.ScaleFrom is not null))
            if (await scaleFrom.ResolveAsync(field, rowInputs, headerInputs, ct) is { } resolved) (result ??= [])[field.Key] = resolved.Scale;
        return result;
    }

    private static string? ValueOf(
        Dictionary<string, Field> visible, string key, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> values,
        IReadOnlyDictionary<string, ReferenceInfo>? refs, FieldDisplayContext display, IReadOnlyDictionary<string, string> userNames,
        IReadOnlyDictionary<string, int>? scales) =>
        visible.TryGetValue(key, out var field)
            ? PrintValueFormat.Format(field, values.GetValueOrDefault(key), display, refs?.GetValueOrDefault(key), userNames, scales?.GetValueOrDefault(key))
            : null;
}

/// <summary>列印用的外殼文件：只有內嵌樣式，沒有腳本；用 srcdoc 顯示時不承接 API 的 CSP，所以文件自帶一份。</summary>
internal static class PrintDocument
{
    /// <summary>印得出客戶 Logo 的文件：標頭與文件用同一份，只多放行同站的圖。直接開啟時兩份同時生效，任一份擋了圖就出不來。</summary>
    private const string LogoCsp = "default-src 'none'; style-src 'unsafe-inline'; img-src 'self'; base-uri 'none'; form-action 'none'";

    public static string HeaderCsp(bool hasLogo) => hasLogo ? LogoCsp : "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'";

    private static string MetaCsp(bool hasLogo) => hasLogo ? LogoCsp : "default-src 'none'; style-src 'unsafe-inline'; img-src data:";

    /// <summary>紙是白的，一律用淺色背景那張；網址是公開的 Logo 端點，高度上限 48px。</summary>
    public static string LogoImage(string version, string? siteName) =>
        $"<img src=\"/api/v3/dynamic/brand/logo?variant={BrandService.BrandSettings.Light}&amp;v={version}\" alt=\"{WebUtility.HtmlEncode(siteName ?? "")}\" style=\"max-height:48px;max-width:100%\">";

    public static string Wrap(string encodedTitle, string body, string locale, bool hasLogo) => $$"""
        <!doctype html>
        <html lang="{{WebUtility.HtmlEncode(locale)}}">
        <head>
        <meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="{{MetaCsp(hasLogo)}}">
        <title>{{encodedTitle}}</title>
        <style>
        @page { size: A4; margin: 12mm; }
        body { font-family: "Noto Sans TC", "PingFang TC", "Microsoft JhengHei", sans-serif; font-size: 12pt; line-height: 1.5; color: #000; }
        table { border-collapse: collapse; width: 100%; }
        th, td { border: 1px solid #444; padding: 4px 6px; text-align: left; vertical-align: top; }
        th { background: #eee; }
        h1, h2, h3 { margin: 0 0 8px; }
        </style>
        </head>
        <body>
        {{body}}
        </body>
        </html>
        """;
}
