using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.Display;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ExportService.Queries.ExportRecords;

/// <summary>匯出 CSV／xlsx（決策 5）：權限 PrintExport，篩選／排序／資料範圍同列表，不分頁。</summary>
public class ExportRecordsHandler(
    IModuleRepository modules, IRecordGate gate, IPermissionRepository permissions, FieldTypeRegistry registry,
    IBusinessTime time, IDynamicAccessGuard guard, ReferenceResolver resolver, ExportOptions options, PolicyService.CachedSystemPolicy policy,
    RequestLocale requestLocale, Common.Localization.IMessageCatalog messages, ConditionViewerSource viewers,
    ScaleFromResolver scales, PlanService.PlanOutputText planOutputs)
    : IRequestHandler<ExportRecordsRequest, ServiceResult>
{
    private const string CsvType = "text/csv; charset=utf-8";
    private const string XlsxType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public async Task<ServiceResult> Handle(ExportRecordsRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (!module.IsReadable() || ModuleRelations.IsDetail(module))
            return ServiceResult.NotFound(RecordMapper.ModuleNotFound);

        var access = await guard.AuthorizeAsync(module, PermissionAction.PrintExport, ct);
        if (access.Permissions is not { } printPerms) return access.Denied!;
        // 匯出不能超出讀取的範圍（共用主檔的範圍逐動作不同，審查必修 2）；沒有 Read 同列印一樣不能匯出
        var readAccess = await guard.AuthorizeAsync(module, PermissionAction.Read, ct);
        if (readAccess.Permissions is not { } readPerms) return readAccess.Denied!;
        var perms = printPerms.Within(readPerms);

        var errors = new Dictionary<string, string[]>();
        var isCsv = request.Format == "csv";
        if (!isCsv && request.Format != "xlsx") errors["format"] = ["格式只能是 csv 或 xlsx"];
        var query = await RecordQueryBuilder.BuildAsync(modules, registry, module, perms, request.Filter, request.SortBy,
            request.SortOrder, request.Q, request.Approval, time.Today, 1, 1, errors, ct, viewer: await viewers.GetAsync(ct), mineOnly: request.MineOnly);
        if (query is null) return ServiceResult.Invalid(errors);
        // 參照條件的目標同樣不能超出列印匯出的範圍（#635）；算總數之前就套
        query = query with { Filter = await ExportReferenceConditions.LimitAsync(query.Filter, modules, gate, ct) };

        // 先只查總數，超過上限就不載入資料列
        var view = gate.With(module, perms);
        var total = (await view.PageAsync(query, ct)).Total;
        if (total > options.MaxRecords)
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["filter"] = [$"匯出最多 {options.MaxRecords} 筆，請加篩選條件"] });
        var rows = (await view.PageAsync(query with { Size = Math.Max(total, 1) }, ct)).Rows;

        // 沒指定語系用請求語系、指定了停用或不認得的用預設語系（D4）
        var lc = requestLocale.For(request.Locale);
        var locale = lc.Locale;
        var display = policy.Display(locale, messages);
        var fields = module.Blocks.OrderBy(b => b.Sequence).ThenBy(b => b.Id)
            .SelectMany(b => b.Fields.OrderBy(f => f.Sequence).ThenBy(f => f.Id))
            .Where(f => f.Status == FieldStatus.Active && perms.CanShow(f)).ToList();
        var userNames = (await permissions.ListUsersAsync(ct)).ToDictionary(u => u.UserId, u => u.DisplayName);
        // 參照標題同樣不能超出列印匯出的範圍（vg1 U4）
        var refs = await resolver.ResolveAsync(view, rows, ct, forExport: true);

        var header = fields.Select(f => f.LabelI18n.Resolve(lc)).ToList();
        var composed = await planOutputs.ForAsync(view, rows, forExport: true, ct, lc);
        var parsed = rows.Select(r => (Record: r, Values: PlanService.PlanOutputText.Visible(new(r.VisibleValues), module, perms, composed.GetValueOrDefault(r.Id)))).ToList();
        var stamp = time.Now.ToString("yyyyMMdd-HHmm");
        // 有位數來源的金額照每筆的位數補零（#532）：CSV 只改小數位（不加千分位），xlsx 仍是數值、只設格式
        var shownKeys = new HashSet<string>(fields.Select(f => f.Key));
        var found = await scales.VisibleAmountScalesAsync(module, rows,
            i => parsed[i].Values.Where(v => shownKeys.Contains(v.Key)).ToDictionary(), ct);
        var amountScales = parsed.Select((p, i) => (p.Record.Id, Scales: found[i])).ToDictionary(x => x.Id, x => x.Scales);
        int? ScaleOf(long recordId, Field f) => amountScales.GetValueOrDefault(recordId) is { } byKey && byKey.TryGetValue(f.Key, out var s) ? s : null;

        if (isCsv)
        {
            var cRows = parsed.Select(p => (IReadOnlyList<string>)fields.Select(f =>
            {
                var text = Text(f, p.Values, display, refs.GetValueOrDefault(p.Record.Id), userNames, ScaleOf(p.Record.Id, f));
                // 公式注入防護套用在數字以外的所有欄位：參照標題、選項標籤等也可能來自使用者輸入
                return FieldDisplay.IsNumericCell(f) || f.Type == FieldType.Percent ? text : CsvWriter.EscapeFormula(text);
            }).ToList());
            return ServiceResult.Success(new ExportFile($"{module.Key}-{stamp}.csv", CsvType, CsvWriter.Write(header, cRows)));
        }

        var xRows = parsed.Select(p => (IReadOnlyList<object>)fields.Select(f =>
        {
            var scale = ScaleOf(p.Record.Id, f);
            var text = Text(f, p.Values, display, refs.GetValueOrDefault(p.Record.Id), userNames, scale);
            if (!FieldDisplay.IsNumericCell(f) || !decimal.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var d)) return text;
            return scale is { } pad ? new XlsxAmount(d, pad, f.Config.Scale ?? 2) : (object)d;
        }).ToList());
        return ServiceResult.Success(new ExportFile(
            $"{module.Key}-{stamp}.xlsx", XlsxType, XlsxWriter.Write(module.NameI18n.Resolve(lc), header, xRows)));
    }

    private static string Text(Field f, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> values, FieldDisplayContext display,
        IReadOnlyDictionary<string, ReferenceInfo>? refs, IReadOnlyDictionary<string, string> userNames, int? amountDecimals) =>
        FieldDisplay.Format(f, values.GetValueOrDefault(f.Key), display, refs?.GetValueOrDefault(f.Key), userNames, amountDecimals);
}
