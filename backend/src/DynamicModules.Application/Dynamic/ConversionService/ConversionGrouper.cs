using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.Display;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Conversions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>一列的分組值：Key 是組合鍵（任一欄空白時 null），Values 依分組欄位順序是要寫進目標的原值；Hidden 是經參照讀到的記錄讀者看不到。</summary>
public sealed record LineGroupValue(string? Key, IReadOnlyList<JsonElement?> Values, bool Hidden);

/// <summary>
/// 分組拆單（K-01）讀分組值：依讀者權限判斷看不看得到每個分組欄位（看不到整個 fail closed），再逐列取值。
/// 經參照（via）讀一層時，參照到的記錄也要在讀者的資料範圍內，否則這一列算看不到（不從看不到的記錄搬值）。
/// 每個請求一份（scoped）；同一請求多列指向同一筆記錄時只讀一次，中間有寫入就重讀。
/// </summary>
public class ConversionGrouper(
    IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, ConversionValidator validator, ReferenceResolver resolver,
    PolicyService.CachedSystemPolicy policy, RequestLocale requestLocale, Common.Localization.IMessageCatalog messages, IWriteJournal journal) : Common.IPerRequestState
{
    /// <summary>一個分組欄位：Owner 是欄位所屬模組（明細本身或 via 目標），OwnerPerms 是讀者對它的讀取權限。</summary>
    public sealed record Part(ConversionGroupKey Key, Field? Via, Field Field, Module Owner, EffectivePermissions OwnerPerms);

    /// <summary>讀者可用的分組設定；Row 是「每列一組」。</summary>
    public sealed record Access(bool Row, IReadOnlyList<Part> Parts);

    private readonly Dictionary<(long Module, long Id, string Scope), (IReadOnlyDictionary<string, JsonElement?>? Values, bool Visible)> _cache = new();
    private int _dataVersion = -1;

    void Common.IPerRequestState.BeginRequest() { _cache.Clear(); _dataVersion = -1; }

    /// <summary>
    /// 讀者看不到任何一個分組欄位（含 via 欄位、via 目標模組沒有讀取權）回 null（呼叫端回 403）；轉換沒有分組不會呼叫。
    /// 設定本身失效（欄位不存在、停用）由定義重驗擋在前面，這裡同樣回 null（fail closed）。
    /// </summary>
    public async Task<Access?> AccessAsync(ConversionLines lines, Module sourceLine, EffectivePermissions linePerms, CancellationToken ct)
    {
        if (lines.GroupBy is not { Count: > 0 } groupBy) return null;
        if (groupBy is [{ Row: true }]) return new Access(true, []);
        var parts = new List<Part>();
        foreach (var key in groupBy)
        {
            if (await validator.GroupFieldAsync(key, sourceLine, ct) is not { } field) return null;
            if (key.ViaFieldId is not { } viaId)
            {
                if (!linePerms.CanSee(field)) return null;
                parts.Add(new Part(key, null, field, sourceLine, linePerms));
                continue;
            }
            var via = sourceLine.Blocks.SelectMany(b => b.Fields).First(f => f.Id == viaId);
            if (!linePerms.CanSee(via)) return null;
            var owner = await modules.GetByKeyAsync(via.Config.RefTarget!.Key, includeChildren: true, ct);
            if (owner is null || !owner.IsReadable()) return null;
            if ((await guard.AuthorizeAsync(owner, PermissionAction.Read, ct)).Permissions is not { } ownerPerms || !ownerPerms.CanSee(field)) return null;
            parts.Add(new Part(key, via, field, owner, ownerPerms));
        }
        return new Access(false, parts);
    }

    /// <summary>一列的分組值；「每列一組」的鍵是列 Id。</summary>
    public async Task<LineGroupValue> ValueAsync(Access access, long lineId, IReadOnlyDictionary<string, JsonElement?> lineValues, CancellationToken ct)
    {
        if (access.Row) return new LineGroupValue(lineId.ToString(CultureInfo.InvariantCulture), [], false);
        var values = new List<JsonElement?>();
        var hidden = false;
        foreach (var part in access.Parts)
        {
            var holder = lineValues;
            if (part.Via is { } via)
            {
                if (ReferenceId(lineValues.GetValueOrDefault(via.Key)) is not { } refId) { values.Add(null); continue; }
                var (refValues, visible) = await OwnerValuesAsync(part, refId, ct);
                if (!visible) hidden = true;
                if (refValues is null || !visible) { values.Add(null); continue; }
                holder = refValues;
            }
            values.Add(holder.GetValueOrDefault(part.Field.Key));
        }
        return new LineGroupValue(hidden ? null : ConversionGrouping.CompositeKey(values.Select(ConversionGrouping.ValueKey)), values, hidden);
    }

    /// <summary>
    /// 分組值給讀者看的文字（預覽用）：參照取讀者看得到的標題（看不到的不洩漏，同記錄讀取），其他照記錄列表的顯示格式；
    /// 多個分組欄位用「／」接起來。
    /// </summary>
    public async Task<string> LabelAsync(Access access, LineGroupValue value, CancellationToken ct)
    {
        var display = policy.Display(requestLocale.Current.Locale, messages);
        var texts = new List<string>();
        for (var i = 0; i < access.Parts.Count; i++)
        {
            var part = access.Parts[i];
            var v = value.Values[i];
            ReferenceInfo? info = null;
            if (part.Field.Type == FieldType.Reference && v is { } raw)
            {
                // 用一筆只有這個欄位的臨時記錄解析標題：權限判斷與一般讀取同一條（目標看不到就是 restricted、不帶標題）
                var fake = new Record { Id = -1, ModuleId = part.Owner.Id, ValuesJson = JsonSerializer.Serialize(new Dictionary<string, JsonElement> { [part.Field.Key] = raw }) };
                info = (await resolver.ResolveAsync(part.Owner, part.OwnerPerms, [fake], ct)).GetValueOrDefault(-1)?.GetValueOrDefault(part.Field.Key);
            }
            texts.Add(FieldDisplay.Format(part.Field, v, display, info, new Dictionary<string, string>()));
        }
        return string.Join("／", texts);
    }

    /// <summary>分組欄位的名稱（讀者語系），給「第 n 列的「欄位」沒有值」用；「每列一組」沒有欄位。</summary>
    public string FieldNames(Access access) =>
        string.Join("／", access.Parts.Select(p => p.Field.LabelI18n.Resolve(requestLocale.Current)));

    /// <summary>
    /// 參照到的記錄的值與讀者看不看得到（#525 修正第二輪）：範圍判斷與取值是同一次查詢（<see cref="IRecordRepository.ListInScopeAsync"/>），
    /// 只用那次查到的值，不另外不帶範圍再讀，免得兩次查詢之間記錄改主體、改值時搬出範圍外的值。
    /// 範圍內未刪除 → 值、看得到；範圍內已刪除、或範圍外但記錄不存在（含已刪除）→ 沒有值、看得到（當空白，同原本語意）；
    /// 範圍外而且記錄存在 → 沒有值、看不到。第二次查詢只用來分辨「不存在」與「看不到」，不取值。
    /// </summary>
    private async Task<(IReadOnlyDictionary<string, JsonElement?>? Values, bool Visible)> OwnerValuesAsync(Part part, long id, CancellationToken ct)
    {
        if (_dataVersion != journal.DataVersion)
        {
            _cache.Clear();
            _dataVersion = journal.DataVersion;
        }
        // 鍵帶範圍：同一個 scope 可能換操作者，不沿用別人的判斷
        var key = (part.Owner.Id, id, part.OwnerPerms.Records.Canonical());
        if (_cache.TryGetValue(key, out var cached)) return cached;
        (IReadOnlyDictionary<string, JsonElement?>? Values, bool Visible) result;
        if ((await records.ListInScopeAsync(part.Owner.Id, [id], part.OwnerPerms.Records, ct)).FirstOrDefault() is { } row)
            result = (row.DeleteFlag ? null : RecordValueProcessor.Parse(row.ValuesJson), true);
        else
            result = (null, (await records.ListExistingAsync(part.Owner.Id, [id], ct)).Count == 0);
        _cache[key] = result;
        return result;
    }

    private static long? ReferenceId(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Number or JsonValueKind.String } v
        && long.TryParse(ReferenceHandler.KeyOf(v), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
}
