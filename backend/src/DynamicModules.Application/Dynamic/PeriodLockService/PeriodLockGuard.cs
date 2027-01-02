using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.PeriodLockService;

/// <summary>
/// 期間鎖定的入口檢查（s3b 設計 §4.5 第一道）：新增、修改、刪除、附件 handler 對「這次要寫的那一筆」先判斷，給出精確的 400（鍵為依據欄位）或 409。
/// 系統身分的寫入（事件效果、自動轉移、整合）不在這裡擋：交給後盾 <see cref="PeriodLockBackstopStage"/>，訊息才指得出是連動寫入、
/// 自動轉移的豁免也只在後盾判斷。後盾一定會跑，這道只為了訊息精確。操作者看不到依據日期欄位（照那一筆判斷，明細看表頭那一筆）時，
/// 整份回應換成 <see cref="HiddenReason"/>：鎖定組與鎖定日就足以推出日期（#637）。
/// </summary>
public sealed class PeriodLockGuard(PeriodLockIndex index, ISystemIdentity system, References.ErrorAudience audience)
{
    public const string Code = "periodLocked";

    /// <summary>
    /// 既有記錄（明細看最上層表頭）已鎖定：明細回 409「表頭已鎖定」；請求改了依據欄位回 400（鍵為依據欄位），其餘 409。
    /// <paramref name="requested"/> 是請求要寫的值，刪除與附件傳 null。<paramref name="touchesDetails"/>：請求帶了明細或子表的列——
    /// 註記豁免只看整份請求，帶明細（含履約手記）就不適用（fl1 審查 N2）。
    /// </summary>
    public async Task<ServiceResult?> RejectLockedAsync(
        Module module, long recordId, IReadOnlyDictionary<string, JsonElement?> saved, IReadOnlyDictionary<string, JsonElement?>? requested, CancellationToken ct,
        bool touchesDetails = false)
    {
        if (system.Active || await index.RecordHitAsync(module, saved, ct) is not { } found) return null;
        var (hit, header) = found;
        if (header is { } h)
            return await audience.OfOperator(h.Module, h.RecordId).SeesAsync(hit.DateField, ct)
                ? ServiceResult.Conflict(PeriodLockMessages.HeaderLocked(h.Module.NameI18n, hit.Group), Code) : HiddenReason.Conflict();
        var key = hit.DateField.Key;
        // 入帳後仍可補的註記欄位月結後照樣能補（fl1 Q1）：請求改到的值全是註記欄位（依據日期欄位除外）就放行，後盾用同一份集合再判一次
        if (requested is not null && !touchesDetails && AnnotationOnly(module, saved, requested, key)) return null;
        if (!await audience.OfOperator(module, recordId).SeesAsync(hit.DateField, ct)) return HiddenReason.Conflict();
        var message = PeriodLockMessages.RecordLocked(hit.DateField, hit.Date, hit.Group);
        return requested is not null && requested.TryGetValue(key, out var value) && !EventService.EventFactLock.Same(value, saved.GetValueOrDefault(key))
            ? ServiceResult.Invalid(key, message, Code) : ServiceResult.Conflict(message, Code);
    }

    /// <summary>既有記錄（明細看最上層表頭）所屬期間已鎖定（系統身分不算）。</summary>
    public async Task<bool> IsLockedAsync(Module module, IReadOnlyDictionary<string, JsonElement?> saved, CancellationToken ct) =>
        !system.Active && await index.RecordHitAsync(module, saved, ct) is not null;

    /// <summary>新增的值落在鎖定期間：400，鍵為依據欄位。</summary>
    public async Task<ServiceResult?> RejectDateAsync(Module module, IReadOnlyDictionary<string, JsonElement?> values, CancellationToken ct) =>
        await DateHitAsync(module, values, ct) is { } hit ? await DateInvalidAsync(module, null, hit, ct) : null;

    /// <summary>
    /// 修改用：同 <see cref="RejectDateAsync"/>，但依據日期沒動時不擋——記錄原本就在鎖定期間，第一道（<see cref="RejectLockedAsync"/>）已判過，
    /// 走到這裡只會是只改入帳後仍可補的註記欄位（fl1 Q1）。
    /// </summary>
    public async Task<ServiceResult?> RejectDateChangeAsync(
        Module module, long recordId, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?> previous, CancellationToken ct) =>
        await DateHitAsync(module, values, ct) is { } hit
            && Raw(values.GetValueOrDefault(hit.DateField.Key)) != Raw(previous.GetValueOrDefault(hit.DateField.Key))
            ? await DateInvalidAsync(module, recordId, hit, ct) : null;

    /// <summary>同 <see cref="RejectDateAsync"/>，給匯入的逐列錯誤用；匯入預覽還沒有依可見性遮欄位名稱（#632）。</summary>
    public async Task<(string Key, MessageRef Message)?> DateErrorAsync(Module module, IReadOnlyDictionary<string, JsonElement?> values, CancellationToken ct) =>
        await DateHitAsync(module, values, ct) is { } hit
            ? (hit.DateField.Key, PeriodLockMessages.DateLocked(hit.DateField, hit.Date, hit.Group)) : null;

    private async Task<PeriodLockHit?> DateHitAsync(Module module, IReadOnlyDictionary<string, JsonElement?> values, CancellationToken ct) =>
        system.Active ? null : await index.HitAsync(module, values, ct);

    /// <param name="recordId">既有的那一筆；新增的還沒有，是 null（只看模組）。</param>
    private async Task<ServiceResult> DateInvalidAsync(Module module, long? recordId, PeriodLockHit hit, CancellationToken ct) =>
        await audience.OfOperator(module, recordId).SeesAsync(hit.DateField, ct)
            ? ServiceResult.Invalid(hit.DateField.Key, PeriodLockMessages.DateLocked(hit.DateField, hit.Date, hit.Group), Code) : HiddenReason.Conflict();

    /// <summary>
    /// 請求和保存值不同的鍵全是本模組的註記欄位（<see cref="EventService.EventFactLock.AnnotationKeysOf"/>，扣掉依據日期欄位）。
    /// 差異與修改的純補註記判斷共用 <see cref="EventService.EventFactLock.ChangedKeys"/>：10.000 對 10、空字串對沒有值不算改，等值重送照擋（fl1 第三次複審 R4）。
    /// </summary>
    private static bool AnnotationOnly(
        Module module, IReadOnlyDictionary<string, JsonElement?> saved, IReadOnlyDictionary<string, JsonElement?> requested, string dateKey)
    {
        var annotations = EventService.EventFactLock.AnnotationKeysOf(module);
        var changed = EventService.EventFactLock.ChangedKeys(module, requested, saved);
        return changed.Count > 0 && changed.All(k => k != dateKey && annotations.Contains(k));
    }

    private static string? Raw(JsonElement? v) => v is { ValueKind: not JsonValueKind.Null } e ? e.GetRawText() : null;
}
