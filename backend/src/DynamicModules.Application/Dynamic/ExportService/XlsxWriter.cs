using ClosedXML.Excel;

namespace DynamicModules.Application.Dynamic.ExportService;

/// <summary>百分比儲存格的值：0.125 顯示成 12.50%。</summary>
public readonly record struct XlsxPercent(decimal Value);

/// <summary>金額儲存格（#532）：值仍是數值，格式補零到 <paramref name="Decimals"/> 位；超過的位數照顯示（最多到 <paramref name="MaxDecimals"/>），不捨掉。</summary>
public readonly record struct XlsxAmount(decimal Value, int Decimals, int MaxDecimals)
{
    /// <summary>Excel 的格式碼；0 位又沒有小數的值不寫小數點（否則整數會顯示成「1,000.」）。</summary>
    public string NumberFormat => Decimals == 0 && Value == decimal.Truncate(Value)
        ? "#,##0"
        : "#,##0." + new string('0', Decimals) + new string('#', Math.Max(0, MaxDecimals - Decimals));
}

/// <summary>xlsx：一個工作表；Cell 為 decimal 的寫成數字儲存格，<see cref="XlsxAmount"/>、<see cref="XlsxPercent"/> 寫成帶格式的數字儲存格，其餘寫文字。</summary>
public static class XlsxWriter
{
    /// <param name="boldRows">要粗體的資料列（從 0 起算，不含表頭）；報表的小計列用。</param>
    /// <param name="indents">第一欄的縮排層數（資料列從 0 起算，不含表頭）；列結構報表用。</param>
    public static byte[] Write(
        string sheetName, IReadOnlyList<string> header, IEnumerable<IReadOnlyList<object>> rows, IReadOnlySet<int>? boldRows = null,
        IReadOnlyDictionary<int, int>? indents = null)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add(SafeSheetName(sheetName));
        for (var c = 0; c < header.Count; c++) ws.Cell(1, c + 1).Value = header[c];
        ws.Row(1).Style.Font.Bold = true;
        var r = 2;
        foreach (var row in rows)
        {
            for (var c = 0; c < row.Count; c++)
            {
                var cell = ws.Cell(r, c + 1);
                if (row[c] is decimal d) cell.Value = d;
                else if (row[c] is XlsxAmount a)
                {
                    cell.Value = a.Value;
                    cell.Style.NumberFormat.Format = a.NumberFormat;
                }
                else if (row[c] is XlsxPercent p)
                {
                    cell.Value = p.Value;
                    cell.Style.NumberFormat.Format = "0.00%";
                }
                else cell.Value = (string)row[c]; // 文字儲存格不會被 Excel 當公式
            }
            if (boldRows?.Contains(r - 2) == true) ws.Row(r).Style.Font.Bold = true;
            if (indents?.GetValueOrDefault(r - 2) is > 0 and var indent) ws.Cell(r, 1).Style.Alignment.Indent = indent;
            r++;
        }
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    /// <summary>工作表名稱：去掉 []:*?/\、截到 31 字元；空字串退回 Sheet1。</summary>
    private static string SafeSheetName(string name)
    {
        var clean = new string(name.Where(ch => "[]:*?/\\".IndexOf(ch) < 0).ToArray());
        if (clean.Length > 31) clean = clean[..31];
        return clean.Length == 0 ? "Sheet1" : clean;
    }
}
