using DynamicModules.Domain.Authorization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 明細列的表頭：模組、呼叫端對表頭的權限、這次存檔後的值、存檔前的值（新增表頭為 null）。
/// CopiedAsIs：表頭照原分錄鏡像過來的欄位鍵（沖銷）；其他情況 null。
/// </summary>
public sealed record HeaderState(
    Module Module, EffectivePermissions Permissions, IReadOnlyDictionary<string, JsonElement?> Values,
    IReadOnlyDictionary<string, JsonElement?>? Previous, IReadOnlySet<string>? CopiedAsIs = null);

/// <summary>上層過濾不通過的一個欄位；Source 為 null 表示過濾設定已失效。</summary>
public sealed record ParentMismatch(Field Child, Field? Source);

/// <summary>
/// 寫入前查出每個「有變動」的參照欄位的合法鍵集合（已定決策 4），結果交給 RecordValueProcessor；
/// 值處理完之後另外檢查上層過濾（<see cref="AddParentErrorsAsync"/>）。
/// </summary>
public class ReferenceValidator(
    IModuleRepository modules, IRecordRepository records, ReferenceProviderRegistry providers, IDynamicAccessGuard guard,
    IMessageCatalog messages, RequestLocale locale, IRecordGate gate)
{
    /// <summary>
    /// 上層過濾（config.parentFilter）：下層有值、而且這次下層或上層有變動時，目標記錄的比對欄位必須等於本次存檔後的上層值；
    /// 上層空白也算不符，設定失效時一律不通過。伺服器內部比對，不看呼叫端對目標模組的讀取權。
    /// </summary>
    /// <param name="values">這次存檔後的值（新增時就是整筆）。</param>
    /// <param name="previous">null 表示新增。</param>
    /// <param name="header">明細列的表頭；其他情況 null。</param>
    /// <param name="copiedAsIs">
    /// 照原分錄鏡像過來的欄位鍵（沖銷）：下層和它的上層都是鏡像值時視同沒有變動的舊值，不檢查；
    /// 上層沒有照抄就照驗。依表頭過濾的看 <see cref="HeaderState.CopiedAsIs"/>。
    /// </param>
    public async Task<IReadOnlyList<ParentMismatch>> MismatchesAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous,
        HeaderState? header, CancellationToken ct, IReadOnlySet<string>? copiedAsIs = null)
    {
        var result = new List<ParentMismatch>();
        var fields = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f is { Type: FieldType.Reference, Status: FieldStatus.Active, Config: { ParentFilter: not null, RefTarget: not null } });
        foreach (var field in fields)
        {
            if (KeyIn(values, field.Key) is not { } child) continue;
            var filter = field.Config.ParentFilter!;
            var sourceKey = $"f_{filter.SourceFieldId}";
            if (copiedAsIs?.Contains(field.Key) == true
                && (filter.OnHeader ? header?.CopiedAsIs : copiedAsIs)?.Contains(sourceKey) == true) continue;
            var parentValues = filter.OnHeader ? header?.Values : values;
            var parentPrevious = filter.OnHeader ? header?.Previous : previous;
            var childChanged = previous is null || KeyIn(previous, field.Key) != child;
            var parentChanged = parentPrevious is not null && parentValues is not null
                && KeyIn(parentPrevious, sourceKey) != KeyIn(parentValues, sourceKey);
            if (!childChanged && !parentChanged) continue;

            var target = await modules.GetByKeyAsync(field.Config.RefTarget!.Key, includeChildren: true, ct);
            if (parentValues is null || ParentFilterRules.Resolve(field.Config, module, header?.Module, target) is not var (source, matching))
                result.Add(new ParentMismatch(field, null));
            else if (KeyIn(parentValues, source.Key) is not { } parent || !await BelongsAsync(target!, child, matching, parent, ct))
                result.Add(new ParentMismatch(field, source));
        }
        return result;
    }

    /// <summary>
    /// <see cref="MismatchesAsync"/> 的錯誤訊息。看不到下層欄位的人，錯誤掛在整筆記錄上。
    /// 訊息只帶呼叫端看得到的欄位名稱（表頭欄位看表頭的權限），不帶目標記錄的實際值。
    /// </summary>
    public async Task<IReadOnlyList<(string Key, string Message)>> ParentErrorsAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous,
        EffectivePermissions permissions, HeaderState? header, CancellationToken ct, IReadOnlySet<string>? copiedAsIs = null)
    {
        var result = new List<(string, string)>();
        foreach (var (field, source) in await MismatchesAsync(module, values, previous, header, ct, copiedAsIs))
        {
            var childVisible = permissions.CanSee(field);
            var key = childVisible ? field.Key : RecordValueProcessor.RecordErrorKey;
            MessageRef message;
            if (source is null)
                message = childVisible
                    ? MessageRef.Of(MessageText.RefParentBroken, field.LabelI18n)
                    : MessageRef.Of(MessageText.RefParentBrokenHidden);
            else
            {
                var parentVisible = (field.Config.ParentFilter!.OnHeader ? header!.Permissions : permissions).CanSee(source);
                message = !childVisible ? MessageRef.Of(MessageText.RefParentMismatchHidden)
                    : parentVisible ? MessageRef.Of(MessageText.RefParentMismatch, field.LabelI18n, source.LabelI18n)
                    : MessageRef.Of(MessageText.RefParentMismatchUnnamed, field.LabelI18n);
            }
            result.Add((key, Text(message)));
        }
        return result;
    }

    /// <summary>把 <see cref="ParentErrorsAsync"/> 的結果併進欄位錯誤；欄位已經有別的錯就保留原本的。</summary>
    public async Task AddParentErrorsAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous,
        EffectivePermissions permissions, HeaderState? header, Dictionary<string, string[]> errors, CancellationToken ct,
        IReadOnlySet<string>? copiedAsIs = null)
    {
        foreach (var (key, message) in await ParentErrorsAsync(module, values, previous, permissions, header, ct, copiedAsIs))
            errors.TryAdd(key, [message]);
    }

    private string Text(MessageRef message) => message.Resolve(messages, locale.Current);

    private static string? KeyIn(IReadOnlyDictionary<string, JsonElement?> values, string fieldKey) =>
        values.TryGetValue(fieldKey, out var raw) && raw is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } v
            && ReferenceHandler.KeyOf(v) is { Length: > 0 } key ? key : null;

    private async Task<bool> BelongsAsync(Module target, string child, Field matching, string parent, CancellationToken ct)
    {
        if (!long.TryParse(child, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
            return false;
        var rows = await records.ListByIdsAsync(target.Id, [id], ct);
        return rows.Count > 0 && KeyIn(RecordValueProcessor.Parse(rows[0].ValuesJson), matching.Key) == parent;
    }


    /// <summary>鍵是 Field.Id；只含有送值、值非 null、且和 previous 不同的啟用中參照欄位。目標模組未啟用或 Read 被拒時集合為空。</summary>
    /// <param name="copiedHidden">
    /// 照原分錄鏡像、而呼叫端看不到的欄位（<see cref="CopiedHidden"/>）：值不是呼叫端挑的，不看他對目標模組的讀取權與資料範圍；
    /// 目標仍須存在，並符合目標狀態守衛。
    /// </param>
    /// <param name="operatorKeys">以系統身分寫入、但值是人送的欄位鍵（簽核人改可編輯欄位）：不可手選的明細追溯只收系統寫的值，人送的沒有合法鍵。</param>
    public async Task<IReadOnlyDictionary<long, IReadOnlySet<string>>> ValidKeysAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> input,
        IReadOnlyDictionary<string, JsonElement?>? previous, CancellationToken ct, IReadOnlySet<long>? copiedHidden = null,
        IReadOnlySet<string>? operatorKeys = null)
    {
        var result = new Dictionary<long, IReadOnlySet<string>>();
        var fields = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f is { Type: FieldType.Reference, Status: FieldStatus.Active, Config.RefTarget: not null });
        foreach (var field in fields)
        {
            if (!input.TryGetValue(field.Key, out var raw) || raw is not { ValueKind: not JsonValueKind.Null } value) continue;
            var key = ReferenceHandler.KeyOf(value);
            if (key is null) continue; // 型別不對，由 ReferenceHandler 回錯
            if (previous is not null && previous.TryGetValue(field.Key, out var prev) && prev is { } p && ReferenceHandler.KeyOf(p) == key) continue;
            result[field.Id] = field.Config.Relation == ReferenceRelation.LineTrace
                ? field.Config.LinePick is null && operatorKeys?.Contains(field.Key) == true ? new HashSet<string>() : await LineTraceKeysAsync(field, key, ct)
                : await ResolveAsync(field.Config.RefTarget!, field.Config.RefGuard, key, copiedHidden?.Contains(field.Id) != true, ct);
        }
        return result;
    }

    /// <summary>
    /// 明細追溯（pb1 設計 D-17）的合法鍵：目標是明細模組，不能對它直接 AuthorizeAsync。欄位必須唯讀（使用者送的值照唯讀規則丟掉，
    /// 只有轉換的系統鍵寫得進去），合法＝該列存在、屬於目標明細模組、它的表頭未刪除；讀取權由轉換 handler 已驗的來源 Read 負責。
    /// 欄位不是唯讀、目標不是明細模組時沒有合法鍵（fail closed）。
    /// </summary>
    private async Task<IReadOnlySet<string>> LineTraceKeysAsync(Field field, string key, CancellationToken ct)
    {
        var none = new HashSet<string>();
        // 可手選的（s2e §4.3）不唯讀：挑選條件、讀取權與範圍已由 LinePickStep 以挑選端點的同一個判斷驗過，這裡只確認列與表頭還在
        if (!field.Config.ReadOnly && field.Config.LinePick is null || field.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } target
            || !long.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
            return none;
        var lineModule = await modules.GetByKeyAsync(target.Key, includeChildren: true, ct);
        if (lineModule is null || ModuleRelations.DetailFieldOf(lineModule) is not { } parentField
            || ModuleRelations.ParentKeyOf(lineModule) is not { } parentKey
            || await modules.GetByKeyAsync(parentKey, includeChildren: false, ct) is not { } parent) return none;
        var lines = await records.ListByIdsAsync(lineModule.Id, [id], ct);
        if (lines.Count == 0 || KeyIn(RecordValueProcessor.Parse(lines[0].ValuesJson), parentField.Key) is not { } headerKey
            || !long.TryParse(headerKey, out var headerId)) return none;
        return (await records.ListByIdsAsync(parent.Id, [headerId], ct)).Count > 0 ? new HashSet<string> { key } : none;
    }

    /// <summary>
    /// 設了參照守衛的模組參照欄位：呼叫端看得到 <paramref name="key"/> 指的記錄、但守衛不符時回 true；
    /// 看不到、不存在、沒設守衛都回 false。判定和寫入管線同一份（#178：轉換用它決定要不要留白）。
    /// Explainable：操作者看得到守衛看的全部欄位，可以說是狀態擋的（vg1 設計 §7.6）。
    /// </summary>
    public async Task<(bool Rejected, bool Explainable)> RejectedByGuardAsync(Field field, string key, CancellationToken ct)
    {
        if (field is not { Type: FieldType.Reference, Status: FieldStatus.Active,
                Config: { RefGuard: { } refGuard, RefTarget: { Kind: ReferenceTarget.ModuleKind } target } }) return (false, false);
        var keys = await ResolveAsync(target, refGuard, key, asCaller: true, ct);
        var explainable = ReferenceEquals(keys, ReferenceHandler.RejectedByGuard);
        return (explainable || ReferenceEquals(keys, ReferenceHandler.RejectedByHiddenGuard), explainable);
    }

    /// <summary>
    /// 操作者讀得到那筆、也看得到整組守衛條件的欄位（不是第一個不成立的那條，短路順序也會透露值）。
    /// 系統身分的寫入同樣看原操作者。已不存在或停用的守衛欄位一律不允許，和值無關，不影響能不能說明。
    /// </summary>
    private async Task<bool> GuardVisibleAsync(Module target, IReadOnlyList<RefGuardConfig> guards, long id, CancellationToken ct) =>
        await gate.SeeForMessageAsync(target, new Record { Id = id, ModuleId = target.Id }, ct) is { } seen
        && target.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active && guards.Any(g => g.FieldId == f.Id)).All(seen.CanSee);

    private async Task<IReadOnlySet<string>> ResolveAsync(
        ReferenceTarget target, IReadOnlyList<RefGuardConfig>? refGuard, string key, bool asCaller, CancellationToken ct)
    {
        if (target.Kind == ReferenceTarget.EntityKind)
        {
            var provider = providers.Get(target.Key);
            if (provider is null) return new HashSet<string>();
            // 停用的不能新選（HRM 設計 §7.1）；值沒變的不會走到這裡（上面已略過）
            var inactive = await provider.InactiveAsync([key], ct);
            return (await provider.TitlesAsync([key], ct)).Keys.Where(k => !inactive.Contains(k)).ToHashSet();
        }

        var targetModule = await modules.GetByKeyAsync(target.Key, includeChildren: true, ct);
        // 值可能是數字或字串形式的 Id（"123"）；字串轉不成整數就沒有合法鍵，由 ReferenceHandler 回 400（不能對字串呼叫 TryGetInt64）
        if (!targetModule.IsWritable()
            || !long.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
            return new HashSet<string>();
        var scope = RecordScope.All;
        if (asCaller)
        {
            var access = await guard.AuthorizeAsync(targetModule, PermissionAction.Read, ct);
            if (access.Permissions is not { } perms) return new HashSet<string>();
            scope = perms.Records;
        }
        var visible = await records.ListVisibleIdsAsync(targetModule.Id, [id], scope, ct);
        if (refGuard is { Count: > 0 } && visible.Count > 0 && !await InAllowedStateAsync(targetModule, refGuard, id, ct))
            return await GuardVisibleAsync(targetModule, refGuard, id, ct) ? ReferenceHandler.RejectedByGuard : ReferenceHandler.RejectedByHiddenGuard;
        return visible.Select(v => v.ToString()).ToHashSet();
    }

    /// <summary>目標記錄通過全部守衛條件：下拉欄位值在允許的選項內、布林欄位等於指定值（沒有值視同否）；守衛欄位已不存在或停用時一律不允許（fail closed）。</summary>
    private async Task<bool> InAllowedStateAsync(Module targetModule, IReadOnlyList<RefGuardConfig> guards, long id, CancellationToken ct)
    {
        var rows = await records.ListByIdsAsync(targetModule.Id, [id], ct);
        if (rows.Count == 0) return false;
        using var doc = JsonDocument.Parse(rows[0].ValuesJson);
        foreach (var guard in guards)
        {
            var status = targetModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == guard.FieldId && f.Status == FieldStatus.Active);
            if (status is null) return false;
            var found = doc.RootElement.TryGetProperty(status.Key, out var v);
            if (guard.Eq is { } eq)
            {
                if (status.Type != FieldType.Boolean || (found && v.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))) return false;
                if ((found && v.ValueKind == JsonValueKind.True) != eq) return false;
                continue;
            }
            if (!found || v.ValueKind != JsonValueKind.String || !guard.OptionIds.Any(o => v.GetString() == $"opt_{o}")) return false;
        }
        return true;
    }
}
