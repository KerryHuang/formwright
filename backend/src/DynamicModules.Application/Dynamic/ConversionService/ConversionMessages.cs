using System.Globalization;
using DynamicModules.Application.Common;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>轉換數量上限重驗的訊息（pb1 D-02、D-08）；數字一律 invariant 格式、去掉尾零（例 10、2.5）。</summary>
public static class ConversionMessages
{
    /// <summary>D-02：來源明細減量，使已轉量大於新數量。</summary>
    public static MessageRef BelowConverted(decimal converted) => MessageRef.Of(MessageText.ConversionBelowConverted, Number(converted));

    /// <summary>D-08：讀者看得到來源表頭、來源明細與來源數量欄位時，帶來源標題、列次、來源數量與寫入後已轉量。</summary>
    public static MessageRef OverSource(string sourceTitle, string lineNo, decimal sourceQty, decimal converted) =>
        MessageRef.Of(MessageText.ConversionOverSource, sourceTitle, lineNo, Number(sourceQty), Number(converted));

    /// <summary>D-08：三者有一個看不到就用這句，不帶標題與數量。</summary>
    public static MessageRef OverSourceHidden => MessageRef.Of(MessageText.ConversionOverSourceHidden);

    public static string Number(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
}
