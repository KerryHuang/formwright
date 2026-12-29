namespace DynamicModules.Domain.Branding;

/// <summary>公司主色只驗格式（階段 5 設計 D-13）：<c>#RRGGBB</c>；對比調整是呈現，由前端推導。</summary>
public static class BrandColor
{
    /// <summary>合格式時回大寫的色碼，否則 null。值會被前端寫進樣式，所以一個多餘的字元都不收。</summary>
    public static string? Normalize(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(char.IsAsciiHexDigit) ? value.ToUpperInvariant() : null;
}
