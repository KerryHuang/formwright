using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>履約欄位的訊息（s2e 設計 §4.4、§5.5）；數字一律 invariant 格式、去掉尾零。</summary>
public static class TraceTotalMessages
{
    public static MessageRef NotManual(Field f) => MessageRef.Of(MessageText.TraceTotalNotManual, f.LabelI18n);

    public static MessageRef Locked(Field f) => MessageRef.Of(MessageText.TraceTotalLocked, f.LabelI18n);

    public static MessageRef BelowSources(Field f, Disclosed sources) =>
        sources.IsHidden ? BoundHidden : MessageRef.Of(MessageText.TraceTotalBelowSources, f.LabelI18n, sources.Text);

    /// <summary>失效原因（{0}）：寫欄位或模組名稱，不寫內部 Id（審查建議 7）。</summary>
    public static readonly MessageRef BrokenMissing = MessageRef.Of(MessageText.TraceTotalBrokenMissing);
    public static MessageRef BrokenField(Field? field) => field is null ? BrokenMissing : MessageRef.Of(MessageText.TraceTotalBrokenField, field.LabelI18n);
    public static MessageRef BrokenStates(Module module) => MessageRef.Of(MessageText.TraceTotalBrokenStates, module.NameI18n);

    public static ServiceResult DependencyBroken(MessageRef reason) =>
        ServiceResult.Conflict(MessageRef.Of(MessageText.TraceTotalDependencyBroken, reason));

    /// <summary>上限由上限欄位與明細容許比例算出；看不到比例的人只看得到遮蔽的上限（vg1 設計 §7.3）。</summary>
    public static MessageRef OverMax(string title, string lineNo, Field f, decimal value, Disclosed limit) =>
        MessageRef.Of(MessageText.TraceTotalOverMax, title, lineNo, f.LabelI18n, ConversionMessages.Number(value), limit.Text);

    /// <summary>履約欄位在表頭（s3c K-04）：沒有列次。</summary>
    public static MessageRef HeaderOverMax(string title, Field f, decimal value, Disclosed limit) =>
        MessageRef.Of(MessageText.TraceTotalHeaderOverMax, title, f.LabelI18n, ConversionMessages.Number(value), limit.Text);

    public static MessageRef BelowMin(string title, string lineNo, Field f, decimal value, Field bound, decimal lower) =>
        MessageRef.Of(MessageText.TraceTotalBelowMin, title, lineNo, f.LabelI18n, ConversionMessages.Number(value), bound.LabelI18n, ConversionMessages.Number(lower));

    public static MessageRef BoundHidden => MessageRef.Of(MessageText.TraceTotalBoundHidden);
}
