using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 轉換複製來的參照欄位不屬於本單上層時改成留白，回一欄一句的提示（pb2 D-15、D-16）。
/// 提示的 Key 是新增流程回報該欄位錯誤用的鍵（明細列是 <c>details.{模組}[{列}].{欄位}</c>）：留白後仍必填時，轉換用它說明原因。
/// 只處理來自 copy 而且轉換視窗沒有送的欄位；使用者自己選的值、失效的過濾設定、凍結欄位照舊交給寫入管線擋。
/// 上層看這次存檔後的值（帶值、預設值、使用者覆寫之後），所以先跑一次不寫入的驗證；留白後再驗一次，連鎖的下層跟著處理。
/// </summary>
public class ConversionParentFilter(
    IModuleRepository modules, RecordCreator creator, DetailWriter details, ReferenceValidator refs, ReferenceResolver resolver,
    IMessageCatalog messages, RequestLocale locale)
{
    /// <summary>把 <paramref name="values"/> 裡不屬於上層的複製值改成 null。</summary>
    public async Task<List<(string Key, MessageRef Message)>> BlankHeaderAsync(
        Module target, EffectivePermissions perms, Dictionary<string, JsonElement?> values, IReadOnlySet<string> copied,
        IReadOnlySet<string> systemKeys, CancellationToken ct)
    {
        var notices = new List<(string Key, MessageRef Message)>();
        var pending = Filtered(target, perms, copied);
        while (pending.Count > 0)
        {
            var saved = (await creator.ValidateAsync(target, perms, values, null, ct, systemKeys)).Values;
            var check = Overlay(saved, values, pending);
            var dropped = (await refs.MismatchesAsync(target, check, null, null, ct))
                .Where(m => m.Source is not null && pending.Contains(m.Child.Key)).ToList();
            if (dropped.Count == 0) break;
            foreach (var m in dropped)
            {
                notices.Add((m.Child.Key, await NoticeAsync(target, new Side(target, perms, check), new Side(target, perms, check), m, ct)));
                values[m.Child.Key] = null;
                pending.Remove(m.Child.Key);
            }
        }
        return notices;
    }

    /// <summary>明細列同樣處理；依表頭過濾的欄位看表頭存檔後的值。要在 <see cref="BlankHeaderAsync"/> 之後呼叫。</summary>
    public async Task<List<(string Key, MessageRef Message)>> BlankRowsAsync(
        Module target, EffectivePermissions perms, Dictionary<string, JsonElement?> headerValues, IReadOnlySet<string> systemKeys,
        string lineModuleKey, List<DetailRowInput> rows, IReadOnlySet<string> copied, CancellationToken ct)
    {
        var notices = new List<(string Key, MessageRef Message)>();
        var line = await modules.GetByKeyAsync(lineModuleKey, includeChildren: true, ct);
        if (line is null || !line.Blocks.SelectMany(b => b.Fields).Any(f => f.Config.ParentFilter is not null && copied.Contains(f.Key)))
            return notices;
        var header = (await creator.ValidateAsync(target, perms, headerValues, null, ct, systemKeys)).Values;
        while (true)
        {
            var plan = await details.PrepareAsync(target, null, PermissionAction.Add,
                new Dictionary<string, List<DetailRowInput>> { [lineModuleKey] = rows }, perms, ct,
                () => Task.FromResult<IReadOnlyDictionary<string, JsonElement?>>(header));
            // 沒有權限等整個請求的失敗，交給接下來的新增回報
            if (plan.Failure is not null || plan.Sets.FirstOrDefault(s => s.Child.Id == line.Id) is not { } set
                || set.Changes.Count != rows.Count) return notices;
            var state = new HeaderState(target, ErrorReader.Fixed(perms), header, null);
            var changed = false;
            for (var i = 0; i < rows.Count; i++)
            {
                var input = rows[i].Values!;
                var pending = Filtered(set.Child, set.Permissions, copied.Where(k => input.GetValueOrDefault(k) is not null));
                if (pending.Count == 0) continue;
                var check = Overlay(set.Changes[i].After!, input, pending);
                var dropped = (await refs.MismatchesAsync(set.Child, check, null, state, ct))
                    .Where(m => m.Source is not null && pending.Contains(m.Child.Key)).ToList();
                if (dropped.Count == 0) continue;
                var blanked = new Dictionary<string, JsonElement?>(input);
                foreach (var m in dropped)
                {
                    var own = new Side(set.Child, set.Permissions, check);
                    var parent = m.Child.Config.ParentFilter!.OnHeader ? new Side(target, perms, header) : own;
                    notices.Add(($"details.{lineModuleKey}[{i}].{m.Child.Key}", await NoticeAsync(target, own, parent, m, ct)));
                    blanked[m.Child.Key] = null;
                }
                rows[i] = rows[i] with { Values = blanked };
                changed = true;
            }
            if (!changed) return notices;
        }
    }

    /// <summary>成功回應用的提示文字（請求語系，相同的句子只留一句）。</summary>
    public List<string> Texts(IEnumerable<(string Key, MessageRef Message)> notices) =>
        notices.Select(n => n.Message.Resolve(messages, locale.Current)).Distinct().ToList();

    private sealed record Side(Module Module, EffectivePermissions Permissions, IReadOnlyDictionary<string, JsonElement?> Values);

    /// <summary>設了上層過濾、而且值是複製來的欄位鍵；凍結欄位不留白，讓整個轉換照舊失敗。</summary>
    private static HashSet<string> Filtered(Module module, EffectivePermissions perms, IEnumerable<string> copied)
    {
        var filtered = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Config.ParentFilter is not null && !perms.Frozen.ContainsKey(f.Id)).Select(f => f.Key).ToHashSet();
        filtered.IntersectWith(copied);
        return filtered;
    }

    /// <summary>存檔後的值，下層換成這次要寫入的複製值（驗證沒過的值不一定留在結果裡）。</summary>
    private static Dictionary<string, JsonElement?> Overlay(
        IReadOnlyDictionary<string, JsonElement?> saved, IReadOnlyDictionary<string, JsonElement?> input, IReadOnlySet<string> keys)
    {
        var result = new Dictionary<string, JsonElement?>(saved);
        foreach (var key in keys)
            if (input.TryGetValue(key, out var v)) result[key] = v;
        return result;
    }

    /// <summary>操作者看得到兩個欄位與兩筆記錄的標題時才點名，否則用不帶任何名稱的句子。</summary>
    private async Task<MessageRef> NoticeAsync(Module target, Side own, Side parent, ParentMismatch mismatch, CancellationToken ct)
    {
        var child = await TitleAsync(resolver, own.Module, own.Permissions, own.Values, mismatch.Child, ct);
        var above = await TitleAsync(resolver, parent.Module, parent.Permissions, parent.Values, mismatch.Source!, ct);
        return child is not null && above is not null
            ? MessageRef.Of(MessageText.ConvertParentDropped, mismatch.Child.LabelI18n, child, above, target.NameI18n)
            : MessageRef.Of(MessageText.ConvertParentDroppedUnnamed, target.NameI18n);
    }

    /// <summary>
    /// <paramref name="values"/> 裡 <paramref name="field"/> 指的記錄標題；看不到欄位、讀不到目標或沒有標題回 null（轉換提示不點名）。
    /// </summary>
    internal static async Task<string?> TitleAsync(ReferenceResolver resolver, Module module, EffectivePermissions permissions,
        IReadOnlyDictionary<string, JsonElement?> values, Field field, CancellationToken ct)
    {
        var probe = new Record { ValuesJson = RecordValueProcessor.Serialize(new Dictionary<string, JsonElement?>(values)) };
        var shown = await resolver.ResolveAsync(module, permissions, [probe], ct);
        return shown.GetValueOrDefault(probe.Id)?.GetValueOrDefault(field.Key) is { Title: { Length: > 0 } title } ? title : null;
    }
}
