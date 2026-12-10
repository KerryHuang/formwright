using System.Globalization;
using System.Security.Claims;
using DynamicModules.Application.Dynamic.AccountService.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace DynamicModules.WebAPI.Security;

public static class AuthCookies
{
    public const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;
    public const string StampClaim = "stamp";

    /// <summary>完成登入的時間（Unix 秒，UTC）；AI 服務連接器同意頁判斷「剛登入」用（mcp4 設計 §7.2）。</summary>
    public const string AuthTimeClaim = "authTime";

    /// <summary>簽發 session cookie（不設 IsPersistent，關閉瀏覽器即失效）；登入完成的時間記成 <see cref="AuthTimeClaim"/>。</summary>
    public static Task SignInAsync(HttpContext ctx, AuthUserResponse user) =>
        IssueAsync(ctx, user, ctx.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// 同一個 session 換 stamp 後重簽（改密碼、啟用與關閉雙因素）：沿用原本的登入時間，沒有就不帶——這不是重新登入，
    /// 不能讓「剛登入」的效期因此延長（mcp4 設計 §14.3）。
    /// </summary>
    public static Task ReissueAsync(HttpContext ctx, AuthUserResponse user) => IssueAsync(ctx, user, ctx.User.FindFirstValue(AuthTimeClaim));

    /// <summary>session 的登入時間；沒有這個 claim（上線前發的 cookie）或格式不對回 null。</summary>
    public static DateTime? AuthTimeOf(ClaimsPrincipal user) =>
        long.TryParse(user.FindFirstValue(AuthTimeClaim), NumberStyles.None, CultureInfo.InvariantCulture, out var s)
            ? DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime : null;

    public static Task SignOutAsync(HttpContext ctx) => ctx.SignOutAsync(Scheme);

    private static Task IssueAsync(HttpContext ctx, AuthUserResponse user, string? authTime)
    {
        List<Claim> claims = [new Claim(ClaimTypes.NameIdentifier, user.UserId), new Claim(StampClaim, user.SecurityStamp)];
        if (authTime is not null) claims.Add(new Claim(AuthTimeClaim, authTime));
        return ctx.SignInAsync(Scheme, new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)));
    }
}
