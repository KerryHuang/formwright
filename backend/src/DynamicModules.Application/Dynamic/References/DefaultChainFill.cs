using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 帶值鏈（Config.DefaultChain，s2f 設計 §8.1）：依序取第一個有值的來源寫進 input，回傳這些系統填入的欄位鍵。語意同 fill 的 default 模式：
/// 快照；新增列、鏈上本模組的參照被設定或改成另一筆、或表頭被 $parent 引用的參照改了時重新求值；
/// 使用者在同一個請求把本欄位改成別的值（和保存值不同）就不覆蓋。來源依使用者對來源模組的有效權限與讀取範圍讀，看不到當成空值；
/// 該層宣告 asSystem 時以系統身分讀（只用在唯讀欄位的系統快照）。
/// 在 <see cref="ReferenceFill"/> 之後、RecordValueProcessor.Process 之前呼叫。
/// </summary>
public class DefaultChainFill(IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, LookupReader lookups, LookupCandidates allowed)
{
    /// <param name="parentValues">明細列的表頭值（這次存檔後）；表頭模組或不需要時 null。</param>
    /// <param name="changedParentRefIds">這次請求改了值的表頭參照欄位 Id。</param>
    public async Task<IReadOnlySet<string>> ApplyAsync(
        Module module, Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlyDictionary<long, IReadOnlySet<string>> validRefKeys, IReadOnlyDictionary<string, JsonElement?>? parentValues,
        IReadOnlySet<long> changedParentRefIds, Func<Field, bool> userCanWrite, CancellationToken ct,
        Dictionary<string, JsonElement?>? defaults = null, IReadOnlySet<string>? manual = null)
    {
        var systemKeys = new HashSet<string>();
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        var sources = new Dictionary<long, (Module? Module, EffectivePermissions? Perms)>();
        // 每單位價格要知道選擇欄位的預設值：使用者已填或沒有變動也要算出來
        var wanted = defaults is null ? null : PerUnitPrice.Selectors(module);
        foreach (var field in fields.Where(f => f.Config.DefaultChain is { Count: > 0 }))
        {
            var chain = field.Config.DefaultChain!;
            var skip = previous is not null && !chain.Any(l => l.Lookup is { } t ? t.OwnFieldIds().Any(OwnValueChanged)
                    : l.Parent ? changedParentRefIds.Contains(l.RefFieldId) : OwnRefChanged(l.RefFieldId));
            // 使用者在同一個請求手改了本欄位：不覆蓋（ReferenceFill 的 untouched 判斷）
            skip |= userCanWrite(field) && input.TryGetValue(field.Key, out var typed) && !DefaultChain.IsEmpty(typed)
                && (previous is null || manual?.Contains(field.Key) == true || !Same(typed, previous.GetValueOrDefault(field.Key)));
            var report = wanted?.Contains(field.Id) == true;
            if (skip && !report) continue;

            var candidates = new List<JsonElement?>();
            foreach (var link in chain)
                candidates.Add(link.Lookup is { } table
                    ? await lookups.ValueAsync(module, field, table, MergedRow(), parentValues, null, ct)
                    : await SourceValueAsync(link, RefIdOf(link)));
            // 本欄位有查表候選時，不在候選內的結果往下一項找；全部不合法就留空
            if (field.Config.Lookup?.CandidateFieldId is not null)
                for (var i = 0; i < candidates.Count; i++)
                    if (!await allowed.AllowsAsync(module, field, candidates[i], MergedRow(), parentValues, null, null, ct))
                        candidates[i] = null;
            var resolved = DefaultChain.Resolve(candidates);
            if (report) defaults![field.Key] = resolved;
            if (skip) continue;
            input[field.Key] = resolved;
            systemKeys.Add(field.Key);
        }
        return systemKeys;

        bool OwnValueChanged(long fieldId) =>
            input.TryGetValue(LookupReader.KeyOfField(fieldId), out var after)
            && Domain.Lookups.LookupMatch.KeyOf(after) != Domain.Lookups.LookupMatch.KeyOf(previous?.GetValueOrDefault(LookupReader.KeyOfField(fieldId)));

        Dictionary<string, JsonElement?> MergedRow()
        {
            var row = previous is null ? new Dictionary<string, JsonElement?>() : new Dictionary<string, JsonElement?>(previous);
            foreach (var (key, value) in input) row[key] = value;
            return row;
        }

        bool OwnRefChanged(long refFieldId)
        {
            if (fields.FirstOrDefault(f => f.Id == refFieldId) is not { } r || !userCanWrite(r) || !input.TryGetValue(r.Key, out var after)) return false;
            return KeyOf(after) != KeyOf(previous?.GetValueOrDefault(r.Key));
        }

        // 鏈上參照目前指到的記錄 Id：本模組的參照有改就用請求的值（要通過參照驗證），否則用保存值；$parent 用表頭值
        long? RefIdOf(DefaultChainLink link)
        {
            if (link.Parent) return ParseId(KeyOf(parentValues?.GetValueOrDefault($"f_{link.RefFieldId}")));
            if (fields.FirstOrDefault(f => f.Id == link.RefFieldId) is not { } r) return null;
            if (OwnRefChanged(r.Id))
            {
                var key = KeyOf(input[r.Key]);
                return key is not null && validRefKeys.TryGetValue(r.Id, out var valid) && ParseId(key) is { } id && valid.Contains(id.ToString())
                    ? id : null;
            }
            return ParseId(KeyOf(input.TryGetValue(r.Key, out var v) ? v : previous?.GetValueOrDefault(r.Key)));
        }

        async Task<JsonElement?> SourceValueAsync(DefaultChainLink link, long? recordId)
        {
            if (recordId is not { } id) return null;
            if (!sources.TryGetValue(link.FieldId, out var source))
            {
                var m = await modules.GetByFieldIdAsync(link.FieldId, ct);
                if (m is not null) m = await modules.GetByIdAsync(m.Id, includeChildren: true, ct);
                var read = m is { Status: ModuleStatus.Active } && !link.AsSystem ? (await guard.AuthorizeAsync(m, PermissionAction.Read, ct)).Permissions : null;
                sources[link.FieldId] = source = (m, read);
            }
            // asSystem（格式 22）：系統快照，不看操作者的讀取權（看不到品項旗標的人也要帶到正確的快照，否則檢查會 fail open）
            if (source.Module is not { Status: ModuleStatus.Active } sourceModule || !link.AsSystem && source.Perms is null) return null;
            var sourcePerms = source.Perms;
            var from = sourceModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == link.FieldId && f.Status == FieldStatus.Active);
            if (from is null || sourcePerms is not null && !sourcePerms.CanSee(from)) return null;
            var record = await records.GetAsync(id, ct);
            if (record is null || record.DeleteFlag || record.ModuleId != sourceModule.Id) return null;
            if (sourcePerms is not null && !sourcePerms.InScope(record.OwnerUserId)) return null;   // 讀取範圍外（例：Own、他人擁有）當成空值
            return RecordValueProcessor.Parse(record.ValuesJson).GetValueOrDefault(from.Key);
        }
    }

    private static string? KeyOf(JsonElement? v) => v is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } e ? ReferenceHandler.KeyOf(e) : null;

    private static long? ParseId(string? key) =>
        long.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>以值比較（已存的 JSON 會跳脫非 ASCII 字元，不能比原文）。</summary>
    private static bool Same(JsonElement? a, JsonElement? b)
    {
        if (a is not { } x || b is not { } y || x.ValueKind != y.ValueKind) return false;
        return x.ValueKind switch
        {
            JsonValueKind.String => x.GetString() == y.GetString(),
            JsonValueKind.Number => x.GetDecimal() == y.GetDecimal(),
            _ => x.GetRawText() == y.GetRawText()
        };
    }
}
