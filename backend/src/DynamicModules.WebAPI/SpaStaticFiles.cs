namespace DynamicModules.WebAPI;

/// <summary>
/// 前端建置結果（wwwroot）的回應標頭，一般模式、設定模式與維護模式共用。<c>index.html</c> 回 <c>Cache-Control: no-cache</c>，
/// 每次向伺服器驗證，部署後不沿用舊頁面與舊 bundle；帶雜湊檔名的 <c>assets/*</c> 不動。
/// <c>index.html</c> 另禁止被別的網站嵌入（CSP <c>frame-ancestors 'none'</c>＋<c>X-Frame-Options: DENY</c>）：
/// AI 服務連接器同意頁（mcp4a）防 clickjacking；前端沒有頁面需要被嵌入，整個 SPA 一起加。
/// </summary>
internal static class SpaStaticFiles
{
    public static StaticFileOptions Options() => new()
    {
        OnPrepareResponse = c => ApplyHtmlHeaders(c.Context.Response, c.File.Name),
    };

    /// <summary>不經靜態檔中介層、自己送檔的地方（維護模式）在送出前呼叫。</summary>
    public static void ApplyHtmlHeaders(HttpResponse response, string fileName)
    {
        if (!string.Equals(fileName, "index.html", StringComparison.OrdinalIgnoreCase)) return;
        response.Headers.CacheControl = "no-cache";
        response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
        response.Headers.XFrameOptions = "DENY";
    }
}
