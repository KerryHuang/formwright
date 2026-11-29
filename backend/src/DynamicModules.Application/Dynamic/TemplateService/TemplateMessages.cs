using DynamicModules.Application.Common;

namespace DynamicModules.Application.Dynamic.TemplateService;

/// <summary>範本匯入、匯出的訊息（經 <see cref="Common.Localization.IMessageCatalog"/> 依請求語系解析）。</summary>
public static class TemplateMessages
{
    /// <summary>D-17：範本裡有明細追溯欄位；<paramref name="at"/> 是 &lt;模組&gt;.&lt;欄位&gt;.config.relation。</summary>
    public static MessageRef LineTraceNotSupported(string at) => MessageRef.Of(MessageText.TemplateLineTraceNotSupported, at);
}
