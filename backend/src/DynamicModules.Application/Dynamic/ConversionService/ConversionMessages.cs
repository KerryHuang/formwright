using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>轉換數量上限重驗的訊息（pb1 D-02、D-08）；數字一律 invariant 格式、去掉尾零（例 10、2.5）。</summary>
public static class ConversionMessages
{
    /// <summary>
    /// D-02：來源明細減量，使已轉量大於新數量的上限。允許超轉比例大於 0 時帶新數量與比例（超轉容許設計 D-07，只帶本列自己的數字）。
    /// 比例看不到時固定用帶比例的那一句、比例遮蔽：句型不能透露比例是不是 0（vg1 設計 §7.1）。
    /// </summary>
    public static MessageRef BelowConverted(decimal converted, decimal newQty, Disclosed percent) =>
        !percent.TryGet(out var p) || p > 0
            ? MessageRef.Of(MessageText.ConversionBelowLimit, Number(converted), Number(newQty), percent.Text)
            : MessageRef.Of(MessageText.ConversionBelowConverted, Number(converted));

    /// <summary>
    /// D-08：讀者看得到來源表頭、來源明細與來源數量欄位時，帶來源標題、列次、來源數量與寫入後已轉量；
    /// 允許超轉比例大於 0 時再帶比例與上限（超轉容許設計 D-07）。
    /// 比例看不到時固定用帶比例的那一句，比例與上限都遮蔽（vg1 設計 §7.1）。
    /// </summary>
    public static MessageRef OverSource(string sourceTitle, string lineNo, decimal sourceQty, decimal converted, Disclosed percent) =>
        !percent.TryGet(out var p) || p > 0
            ? MessageRef.Of(MessageText.ConversionOverSourceTolerance, sourceTitle, lineNo, Number(sourceQty), percent.Text,
                percent.IsHidden ? Disclosed.Mask : Number(ConversionTolerance.Limit(sourceQty, p)), Number(converted))
            : MessageRef.Of(MessageText.ConversionOverSource, sourceTitle, lineNo, Number(sourceQty), Number(converted));

    /// <summary>D-08：三者有一個看不到就用這句，不帶標題與數量。</summary>
    public static MessageRef OverSourceHidden => MessageRef.Of(MessageText.ConversionOverSourceHidden);

    /// <summary>D-10：直接送 API 轉不符合明細條件的列（欄位錯誤，繁中原文，依請求語系翻譯）。</summary>
    public const string LineNotMatched = "這一列不符合轉換條件";

    /// <summary>D-09：設計器存檔與執行前重驗時明細條件不合法（欄位錯誤 <c>definition.lines.where</c>）。</summary>
    public const string WhereInvalid = "明細條件必須是來源明細（或它的一個參照欄位指向的模組）上啟用中的下拉欄位，並至少勾選一個啟用中的選項";

    /// <summary>轉換時超過上限、且允許超轉比例大於 0（欄位錯誤；超轉容許設計 D-07）。</summary>
    public static MessageRef OverLimit => MessageRef.Of(MessageText.ConversionOverLimit);

    /// <summary>
    /// 允許超轉比例超出範圍（超轉容許設計 D-03）：套件驗證用繁中原文；
    /// 設計器的欄位錯誤 <c>definition.lines.tolerancePercent</c> 換成同一句的訊息鍵，才會依請求語系顯示。
    /// </summary>
    public static readonly string ToleranceOutOfRange = $"允許超轉比例必須介於 0 到 {ConversionTolerance.MaxPercent}，小數最多兩位";

    public static string Number(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
}
