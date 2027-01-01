using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>履約計算的依賴失效在哪裡：欄位、整個模組的狀態，或已經不在了（兩個都是 null）。</summary>
public sealed record TraceBroken(Module? Module = null, Field? Field = null)
{
    public static readonly TraceBroken Missing = new();
}

/// <summary>履約欄位的訊息（s2e 設計 §4.4、§5.5）；數字一律 invariant 格式、去掉尾零。</summary>
public static class TraceTotalMessages
{
    /// <param name="label">欄位名稱；操作者看不到時是替代字（#637）。</param>
    public static MessageRef NotManual(object label) => MessageRef.Of(MessageText.TraceTotalNotManual, label);

    public static MessageRef Locked(object label) => MessageRef.Of(MessageText.TraceTotalLocked, label);

    public static MessageRef BelowSources(Field f, Disclosed sources) =>
        sources.IsHidden ? BoundHidden : MessageRef.Of(MessageText.TraceTotalBelowSources, f.LabelI18n, sources.Text);

    /// <summary>失效原因（{0}）：寫欄位或模組名稱，不寫內部 Id（審查建議 7）。給管理整合與應用程式的人看，不看可見性。</summary>
    public static MessageRef Reason(TraceBroken broken) => broken switch
    {
        { Field: { } field } => MessageRef.Of(MessageText.TraceTotalBrokenField, field.LabelI18n),
        { Module: { } module } => MessageRef.Of(MessageText.TraceTotalBrokenStates, module.NameI18n),
        _ => MessageRef.Of(MessageText.TraceTotalBrokenMissing)
    };

    /// <summary>寫入被擋時給操作者看的失效原因：模組讀不到或欄位看不到，就只說有看不到的欄位（#637）。</summary>
    public static async Task<ServiceResult> DependencyBrokenAsync(TraceBroken broken, IRecordGate gate, CancellationToken ct)
    {
        var visible = broken.Module is not { } module
            || await gate.OpenForMessageAsync(module, ct) is ModuleView view && (broken.Field is not { } field || view.Perms.CanSee(field));   // 失效多半是欄位停用，只看權限、不看狀態
        return ServiceResult.Conflict(MessageRef.Of(MessageText.TraceTotalDependencyBroken, visible ? Reason(broken) : MessageRef.Of(MessageText.HiddenFieldName)));
    }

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
