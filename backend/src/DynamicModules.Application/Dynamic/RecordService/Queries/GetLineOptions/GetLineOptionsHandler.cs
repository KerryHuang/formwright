using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.Display;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetLightRecords;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Queries.GetLineOptions;

/// <summary>Match 是 linePick.match 本單這邊的值（eq 欄位鍵 → 值，s3c K-07）；缺任一個沒有候選。</summary>
public record GetLineOptionsRequest(long FieldId, string? Keyword, int Page, int Size, IReadOnlyDictionary<string, string?>? Match = null) : IRequest<ServiceResult>;

/// <summary>
/// 挑選清單的一列：Fields 的鍵是 pickerFields 中呼叫者看得到的欄位代號，值是顯示文字（前端只顯示）。
/// Defaults（s3c K-07）是 linePick.defaults 的預設值：鍵是本模組目的欄位鍵、值是追溯列來源欄位的原始值，呼叫者看不到的來源欄位不給。
/// </summary>
public record LineOptionItem(string Id, string Label, string HeaderId, IReadOnlyDictionary<string, string> Fields,
    IReadOnlyDictionary<string, JsonElement?>? Defaults = null);

/// <summary>
/// Columns（s3c K-07）：Fields 各鍵的欄名，依 pickerFields 順序，多選挑選器的表格標題用。
/// Reason：呼叫者看不到挑選條件而不給清單的原因（vg1 設計 §7.3），前端直接顯示；其他情況 null。
/// </summary>
public record LineOptionPage(IReadOnlyList<LineOptionItem> Items, int Total, IReadOnlyList<LineOptionColumn>? Columns = null, string? Reason = null);

/// <summary>Format：金額與數字結果的計算欄位的型別與位數設定，前端用和記錄清單、詳情同一個格式化（千分位、有位數來源時不補零，s3c6 走查 r2、I-69）；其他欄位為 null、照 Fields 的文字顯示。</summary>
public record LineOptionColumn(string Key, Domain.ValueObjects.I18nText Label, LineOptionFormat? Format = null);

/// <summary>Type 是欄位型別（序列化同模組 schema）；ScaleFrom 表示位數依每筆的來源欄位決定，Scale 只是上限。</summary>
public record LineOptionFormat(FieldType Type, int? Scale, string? ResultType, bool ScaleFrom);

/// <summary>
/// 可手選明細追溯的挑選清單（s2e 設計 §4.3）：<c>GET fields/{fieldId}/line-options</c>。只接受宣告了 linePick 的啟用中欄位（其他 404）；
/// 欄位屬於整合而整合不是 Active 時 404。呼叫者要對欄位所在模組有 Add 或 Edit、而且欄位對他可編輯，否則 403。
/// 候選判斷與寫入驗證同一份（<see cref="LinePickSelector"/>）。size 預設 20、上限 50（同 records/light），page 從 1 起。
/// </summary>
public class GetLineOptionsHandler(
    IModuleRepository modules, IAppRepository apps, IDynamicAccessGuard guard, LinePickSelector selector,
    ReferenceResolver resolver, IPermissionRepository permissions, PolicyService.CachedSystemPolicy policy, RequestLocale requestLocale,
    Common.Localization.IMessageCatalog messages, IntegrationReconciler reconciler, IConversionRepository conversions,
    ConversionLedger ledger, TraceService.FulfillsOffset fulfills, ConversionSourcesVisibility visibility)
    : IRequestHandler<GetLineOptionsRequest, ServiceResult>
{
    /// <summary>
    /// 登記不可信（含 id 指到別的欄位）時，這個欄位會不會是它建的：安裝過、欄位在擁有者的模組上而且不是積木包自己的欄位；宣告可信就再看它有沒有在這個模組宣告可手選的欄位。
    /// </summary>
    private async Task<bool> MayOwnAsync(App owner, AppIntegration row, Module module, Field field, CancellationToken ct)
    {
        if (!row.Installed || owner.Modules.FirstOrDefault(m => m.ModuleId == module.Id) is not { } member) return false;
        var (decl, items) = IntegrationRegistry.Read(owner, row);
        if (decl is not null && items is not null && !await IntegrationIdentity.FieldsMisplacedAsync(owner, items, modules, ct)) return false;
        if (decl is not null && !decl.Fields.Any(f => f.Module == member.Code && f.Config.ValueKind == System.Text.Json.JsonValueKind.Object && f.Config.TryGetProperty("linePick", out _))) return false;
        return !(await apps.GetBindingsAsync(owner.Id, ct)).Fields.Values.Contains(field.Id);
    }

    public async Task<ServiceResult> Handle(GetLineOptionsRequest request, CancellationToken ct)
    {
        var module = await modules.GetByFieldIdAsync(request.FieldId, ct);
        var field = module?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == request.FieldId);
        if (module is null || !module.IsWritable() || field is not { Status: FieldStatus.Active, Config.LinePick: not null })
            return ServiceResult.NotFound(RecordMapper.ModuleNotFound);
        // 整合建立的欄位：整合此刻要推導為運作中（同基準量開放的判斷，審查建議 10），儲存的狀態也要是 Active
        // 整合讀不出來（#578）：這個欄位是它的、或分不出是不是它的，授權檢查之後明確拒絕
        List<App>? appList = null;
        MessageRef? unreadable = null;
        var rows = await apps.ListIntegrationsAsync(ct);
        var registrants = rows.Where(r => IntegrationRegistry.Items(r)?.Fields.Any(f => f.FieldId == field.Id) == true).ToList();
        foreach (var row in registrants.Count > 0 ? registrants : rows)
        {
            var owner = (appList ??= await apps.ListAsync(ct)).FirstOrDefault(a => a.Id == row.AppId);
            // 沒有整合登記它：只有登記不可信的整合可能是擁有者
            if (registrants.Count == 0 && (owner is null || !await MayOwnAsync(owner, row, module, field, ct))) continue;
            if (owner is not null && (registrants.Count == 0 || IntegrationRegistry.Damage(owner, row) is not null)) unreadable = IntegrationRegistry.Unreadable(owner, row);
            else if (row.Status != IntegrationStatus.Active || !await reconciler.IsRunningAsync(row, appList, ct)) return ServiceResult.NotFound(RecordMapper.ModuleNotFound);
        }

        // 明細模組的欄位看表頭的授權（同明細寫入）
        EffectivePermissions? perms = null;
        foreach (var action in new[] { PermissionAction.Add, PermissionAction.Edit })
        {
            var access = Domain.Modules.ModuleRelations.ParentKeyOf(module) is { } parentKey
                         && await modules.GetByKeyAsync(parentKey, includeChildren: true, ct) is { } parent
                ? await guard.AuthorizeDetailAsync(parent, module, action, ct)
                : await guard.AuthorizeAsync(module, action, ct);
            if (access.Permissions is { } p && p.CanWrite(field)) { perms = p; break; }
        }
        if (perms is null) return ServiceResult.Forbidden();
        if (unreadable is not null) return ServiceResult.Conflict(unreadable);

        var page = Math.Max(request.Page, 1);
        var size = request.Size <= 0 ? GetLightRecordsHandler.DefaultSize : Math.Min(request.Size, GetLightRecordsHandler.MaxSize);
        if (await selector.ScopeAsync(field, asSystem: false, ct) is not { } scope)
            return ServiceResult.Success(new LineOptionPage([], 0));
        if (scope.ConditionHidden)
            return ServiceResult.Success(new LineOptionPage([], 0, Reason: messages.Get(requestLocale.Current, MessageText.LinePickConditionHidden)));
        var keyword = string.IsNullOrWhiteSpace(request.Keyword) ? null : request.Keyword.Trim();
        var mine = field.Config.LinePick!.Match is { Count: > 0 } match
            ? match.ToDictionary(m => m.EqFieldId, m => request.Match?.GetValueOrDefault($"f_{m.EqFieldId}") is { Length: > 0 } v ? v : null)
            : null;
        var all = await selector.CandidatesAsync(scope, keyword, null, ct, mine);
        // #531：只濾清單（分頁之前，Total 才對）；存檔檢查照舊
        if (field.Config.LinePick!.RemainingOnly && all.Count > 0) all = await WithRemainingAsync(scope, module, all, ct);
        var slice = all.Skip((page - 1) * size).Take(size).ToList();

        // pickerFields：依追溯列模組的欄位可見性逐欄決定，值與記錄列表同一套顯示格式（小數例外：去尾零）
        var shown = (field.Config.LinePick!.PickerFieldIds ?? [])
            .Select(id => scope.LineModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active))
            .OfType<Field>().Where(f => scope.LinePerms!.CanSee(f)).ToList();
        var display = policy.Display(requestLocale.Current.Locale, messages);
        var userNames = shown.Any(f => f.Type == FieldType.User)
            ? (await permissions.ListUsersAsync(ct)).ToDictionary(u => u.UserId, u => u.DisplayName)
            : new Dictionary<string, string>();
        // 參照的顯示文字沿用判斷候選時讀到的那份列值，不用 id 重讀（vg1 設計 §7.3）：重讀會帶出判斷之後才改的值
        IReadOnlyList<Record> lineRows = shown.Any(f => f.Type == FieldType.Reference) ? slice.Select(c => c.Row).ToList() : [];
        var refs = lineRows.Count > 0 ? await resolver.ResolveAsync(scope.LineModule, scope.LinePerms!, lineRows, ct) : null;

        var defaults = (field.Config.LinePick!.Defaults ?? [])
            .Select(d => (From: scope.LineModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == d.From && f.Status == FieldStatus.Active), To: $"f_{d.To}"))
            .Where(d => d.From is not null && scope.LinePerms!.CanSee(d.From)).ToList();
        var items = slice.Select(c => new LineOptionItem(c.Id.ToString(), c.Label, c.HeaderId.ToString(),
            shown.ToDictionary(f => f.Key, f => f.Type == FieldType.Decimal && c.Values.GetValueOrDefault(f.Key) is { ValueKind: JsonValueKind.Number } n
                ? n.GetDecimal().ToString("0.############################", CultureInfo.InvariantCulture)   // 走查 W2：小數去尾零，和表單明細表格一致
                : FieldDisplay.Format(f, c.Values.GetValueOrDefault(f.Key), display,
                    refs?.GetValueOrDefault(c.Id)?.GetValueOrDefault(f.Key), userNames)),
            defaults.Count == 0 ? null : defaults.ToDictionary(d => d.To, d => c.Values.GetValueOrDefault(d.From!.Key)))).ToList();
        return ServiceResult.Success(new LineOptionPage(items, all.Count, shown.Select(f => new LineOptionColumn(f.Key, f.LabelI18n, FormatOf(f))).ToList()));
    }

    /// <summary>已無可轉量的列拿掉；沒有以本欄位當追溯欄位的轉換時照舊全列。</summary>
    private async Task<IReadOnlyList<LinePickCandidate>> WithRemainingAsync(
        LinePickScope scope, Module targetLine, IReadOnlyList<LinePickCandidate> all, CancellationToken ct)
    {
        var used = (await conversions.ListAsync(ct))
            .Where(c => c.Definition.Lines is { } l && l.SourceLineFieldId == scope.Field.Id && l.SourceModuleKey == scope.LineModule.Key).ToList();
        if (used.Count == 0) return all;
        var exhausted = await ConversionRemaining.ExhaustedAsync(ledger, fulfills, visibility, modules, used, targetLine, scope.LineModule, scope.LinePerms!,
            all.ToDictionary(c => c.Id, c => c.Values), ct);
        return all.Where(c => !exhausted.Contains(c.Id)).ToList();
    }

    /// <summary>金額欄位與結果是數字或金額的公式、彙總帶格式設定（Fields 的文字是補到位數上限的數字，由前端重新格式化）；其他欄位 null。</summary>
    private static LineOptionFormat? FormatOf(Field f) =>
        f.Type == FieldType.Currency || (f.Type is FieldType.Formula or FieldType.Rollup && f.Config.ResultType is "number" or "currency")
            ? new LineOptionFormat(f.Type, f.Config.Scale, f.Config.ResultType, f.Config.ScaleFrom is not null)
            : null;
}
