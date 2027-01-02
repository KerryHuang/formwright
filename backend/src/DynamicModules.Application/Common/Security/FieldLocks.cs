using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Common.Security;

/// <summary>
/// 生命週期鎖（共用主檔設計 §7）：貢獻欄位的貢獻者不是 Open 時，欄位凍結，所有寫入者都不能改它。
/// 兩道：<see cref="Dynamic.RecordService.RecordValueProcessor"/> 對「明確給了不同的值」整筆 409（<see cref="FrozenFieldException"/>）；
/// 各寫回 ValuesJson 的落地點再用 <see cref="Restore"/> 把凍結欄位蓋回舊值。查詢結果在同一個請求內快取。
/// </summary>
public sealed class FieldLocks(ISharedMasterRepository shared, GrantEpoch epoch)
{
    private int? _seen;
    private static readonly IReadOnlyDictionary<long, FieldLock> None = new Dictionary<long, FieldLock>();
    private readonly Dictionary<long, IReadOnlyDictionary<long, FieldLock>> _cache = new();

    public async Task<IReadOnlyDictionary<long, FieldLock>> FrozenAsync(Module module, CancellationToken ct)
    {
        // 貢獻欄位建立時都標了限定可見：載入了欄位、又沒有任何限定可見欄位的模組不必查（一般模組零成本）
        if (module.Blocks.Count > 0 && !module.Blocks.SelectMany(b => b.Fields).Any(f => f.VisibilityRestricted)) return None;
        return await FrozenAsync(module.Id, ct);
    }

    public async Task<IReadOnlyDictionary<long, FieldLock>> FrozenAsync(long moduleId, CancellationToken ct)
    {
        if (epoch.RequestChanged(ref _seen)) _cache.Clear();
        if (_cache.TryGetValue(moduleId, out var hit)) return hit;
        var locks = (await shared.ListContributedFieldsAsync(moduleId, ct)).Where(c => c.AppStatus != AppStatus.Open)
            .GroupBy(c => c.FieldId).ToDictionary(g => g.Key, g => new FieldLock(g.First().AppKey, g.First().AppName));
        return _cache[moduleId] = locks.Count == 0 ? None : locks;
    }

    /// <summary>
    /// 刪除記錄要清空的參照欄位裡，第一個凍結的（清空也算寫入，設計 §7 凍結第 5 點）；都沒有回 null。
    /// <paramref name="visible"/> 判斷使用者看不看得到那筆來源的那個欄位，看不到就回通用訊息（複審 N2）。
    /// </summary>
    public async Task<MessageRef?> RejectClearAsync(IEnumerable<(Record Record, Field Field)> cleared, Func<Record, Field, Task<bool>> visible,
        CancellationToken ct)
    {
        foreach (var (record, field) in cleared)
            if ((await FrozenAsync(field.ModuleId, ct)).TryGetValue(field.Id, out var owner))
                return FrozenFieldException.MessageOf(field, owner, await visible(record, field));
        return null;
    }

    /// <summary>把凍結欄位加進有效權限：Frozen 給寫入管線，ReadOnlyFieldIds 給畫面；雜湊跟著變，前端快取才會更新。</summary>
    public async Task<EffectivePermissions> ApplyAsync(Module module, EffectivePermissions perms, CancellationToken ct)
    {
        var locks = await FrozenAsync(module, ct);
        if (locks.Count == 0) return perms;
        var ids = string.Join(",", locks.Keys.Order());
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{perms.Hash}|z:{ids}")))[..8].ToLowerInvariant();
        return perms with { ReadOnlyFieldIds = perms.ReadOnlyFieldIds.Union(locks.Keys).ToHashSet(), Frozen = locks, Hash = hash };
    }

    /// <summary>落地點的第二道：凍結欄位一律以舊值覆蓋（新增時沒有舊值，就是沒有值）。</summary>
    public static void Restore(Module module, IReadOnlyDictionary<long, FieldLock> locks,
        IReadOnlyDictionary<string, JsonElement?>? previous, Dictionary<string, JsonElement?> values)
    {
        if (locks.Count == 0) return;
        foreach (var field in module.Blocks.SelectMany(b => b.Fields).Where(f => locks.ContainsKey(f.Id)))
            if (previous is not null && previous.TryGetValue(field.Key, out var old) && old is not null) values[field.Key] = old;
            else values.Remove(field.Key);
    }

    public async Task RestoreAsync(Module module, IReadOnlyDictionary<string, JsonElement?>? previous, Dictionary<string, JsonElement?> values, CancellationToken ct) =>
        Restore(module, await FrozenAsync(module, ct), previous, values);
}

/// <summary>
/// 對凍結欄位明確給了不同的值：整個請求 409（WebAPI 的例外處理轉成回應），交易回滾。
/// 使用者看不到的欄位（visible 為 false，例如帶值寫進去的系統寫入）只回通用訊息，不帶欄位名、應用程式名與欄位 id，免得探測隱藏值（第三輪 3）。
/// </summary>
/// <paramref name="logLocale"/> 是 <see cref="Exception.Message"/>（給記錄與測試）的語系＝系統預設語系（N1，使用者 2026-11-20 裁決）；null 為繁中。
public sealed class FrozenFieldException(Field field, FieldLock owner, bool visible = true, LocaleContext? logLocale = null)
    : Exception(MessageOf(field, owner, visible).Resolve(logLocale?.Locale ?? I18nText.FallbackLocale, fallbacks: logLocale?.Fallbacks))
{
    /// <summary>依語系的訊息（欄位標籤與應用程式名稱也依語系挑）；<see cref="Exception.Message"/> 是系統預設語系，給記錄與測試用。</summary>
    public static MessageRef MessageOf(Field field, FieldLock owner, bool visible = true) =>
        visible ? MessageRef.Of(MessageText.FrozenField, field.LabelI18n, owner.AppName) : MessageRef.Of(MessageText.FrozenFieldHidden);

    public MessageRef Text { get; } = MessageOf(field, owner, visible);
    public bool Visible { get; } = visible;
    public long FieldId { get; } = field.Id;
    public string AppKey { get; } = owner.AppKey;
}
