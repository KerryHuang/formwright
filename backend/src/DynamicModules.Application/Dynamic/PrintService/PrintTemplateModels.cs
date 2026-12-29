using System.Text.RegularExpressions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PrintService;

public record PrintTemplateInput(string Key, I18nText Name, string Body, bool Active);

/// <summary>設計器看到的完整定義（含內文）。</summary>
public record PrintTemplateResponse(string Key, I18nText Name, string Body, bool Active);

/// <summary>一般使用者看到的清單項目：只有鍵與名稱，不含範本內文。</summary>
public record PrintTemplateOption(string Key, I18nText Name);

/// <summary>Csp：直接開啟這份文件時回應標頭要帶的政策；和文件自己帶的那份由同一處決定。</summary>
public record PrintedDocument(string Html, string Csp);

public static class PrintTemplateRules
{
    public const int MaxBodyLength = 100_000;
    /// <summary>範本名稱每語最長字元數（存檔驗證與語系包 designData 共用；技術限制）。</summary>
    public const int MaxNameLength = 100;
    public const string NotFound = "找不到列印範本";

    /// <summary>範本鍵最長字元數（技術限制）；<see cref="KeyPattern"/> 與 GET /me limits 都用它。</summary>
    public const int MaxKeyLength = 40;

    // 首字另算，所以後段最多 MaxKeyLength - 1。目前接受的集合同 CodeFormats.ModuleKey，但長度上限跟著本類別的 MaxKeyLength（/me limits 對外提供），故分開寫
    private static readonly Regex Key = new($"^[a-z][a-z0-9-]{{1,{MaxKeyLength - 1}}}$", RegexOptions.Compiled);

    public static Regex KeyPattern() => Key;

    public static PrintTemplateResponse ToResponse(this PrintTemplate t) => new(t.Key, t.NameI18n, t.Body, t.Active);
}
