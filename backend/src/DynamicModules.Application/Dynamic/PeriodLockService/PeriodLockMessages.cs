using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PeriodLockService;

/// <summary>期間鎖定的使用者訊息（s3b 設計 §13）。日期一律 ISO（yyyy-MM-dd），鎖定組與欄位名稱是多語文字，依讀者語系解析。</summary>
public static class PeriodLockMessages
{
    public static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Through(PeriodLockGroup g) => g.LockedThrough is { } t ? Iso(t) : "";

    /// <param name="visible">收到訊息的人看得到依據日期欄位；看不到就不說欄位名稱與日期（#637）。</param>
    public static MessageRef DateLocked(Field field, DateOnly date, PeriodLockGroup g, bool visible) => visible
        ? MessageRef.Of(MessageText.PeriodLockDateLocked, field.LabelI18n, Iso(date), g.NameI18n, Through(g))
        : MessageRef.Of(MessageText.PeriodLockDateLockedHidden, g.NameI18n, Through(g));

    /// <param name="visible">同 <see cref="DateLocked"/>。</param>
    public static MessageRef RecordLocked(Field field, DateOnly date, PeriodLockGroup g, bool visible) => visible
        ? MessageRef.Of(MessageText.PeriodLockRecordLocked, field.LabelI18n, Iso(date), g.NameI18n, Through(g))
        : MessageRef.Of(MessageText.PeriodLockRecordLockedHidden, g.NameI18n, Through(g));

    public static MessageRef HeaderLocked(I18nText headerModule, PeriodLockGroup g) =>
        MessageRef.Of(MessageText.PeriodLockHeaderLocked, headerModule, g.NameI18n, Through(g));

    public static MessageRef EffectBlocked(PeriodLockGroup g, I18nText module) =>
        MessageRef.Of(MessageText.PeriodLockEffectBlocked, g.NameI18n, Through(g), module);

    /// <summary>未完成記錄擋下；筆數不能全部透露給呼叫者（null，審查必修 1）時用不含數字的訊息。</summary>
    public static MessageRef OpenRecords(int? count) =>
        count is { } n ? MessageRef.Of(MessageText.PeriodLockOpenRecords, n) : MessageRef.Of(MessageText.PeriodLockOpenRecordsUncounted);
    public static MessageRef DefineOpenRecords(int? count) =>
        count is { } n ? MessageRef.Of(MessageText.PeriodLockDefineOpenRecords, n) : MessageRef.Of(MessageText.PeriodLockDefineOpenRecordsUncounted);
    public static MessageRef NoRight(PeriodLockGroup g, bool unlock) =>
        MessageRef.Of(unlock ? MessageText.PeriodLockNoUnlockRight : MessageText.PeriodLockNoLockRight, g.NameI18n);
    public static MessageRef FieldGuard(string key, PeriodLockGroup g) => MessageRef.Of(key, g.NameI18n);
    public static MessageRef TooMany(int max) => MessageRef.Of(MessageText.PeriodLockTooMany, max);
    public static MessageRef AppOwned(I18nText appName) => MessageRef.Of(MessageText.PeriodLockAppOwned, appName);
    public static MessageRef Of(string key) => MessageRef.Of(key);
}
