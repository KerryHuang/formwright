using System.Text.Json;
using DynamicModules.Application.Common;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace DynamicModules.WebAPI.Controllers.v3.Dynamic;

/// <summary>
/// 模型繫結前把請求本文設成可重讀，讓動作方法分得出「鍵沒帶」和「鍵帶了 null」（最終審查 F契2：
/// 積木包宣告的設定沒帶保留、明確清掉要拒絕；繫結後的 DTO 兩者都是 null）。
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class BufferBodyAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context) => context.HttpContext.Request.EnableBuffering();

    public void OnResourceExecuted(ResourceExecutedContext context) { }
}

/// <summary>請求本文沿 path 走到最後一個鍵的結果：Duplicate＝路徑上某層有大小寫不分的同名鍵（複審 G3）。</summary>
public enum BodyKeyState { Absent, Present, ExplicitNull, Duplicate }

public static class ExplicitNullBody
{
    /// <summary>
    /// 請求本文（JSON）沿著 path 走到最後一個鍵的狀態。鍵名比對不分大小寫（同 MVC 繫結）；本文不是 JSON 時回 Absent。
    /// 路徑上任一層（含最後一層）有大小寫不分的重複鍵回 Duplicate：重複時偵測和 MVC 繫結可能取到不同的值，呼叫端要拒絕（複審 G3）。
    /// </summary>
    public static async Task<BodyKeyState> ReadAsync(Microsoft.AspNetCore.Http.HttpRequest request, params string[] path)
    {
        if (!request.Body.CanSeek) return BodyKeyState.Absent;
        request.Body.Position = 0;
        try
        {
            using var doc = await JsonDocument.ParseAsync(request.Body);
            var node = doc.RootElement;
            for (var i = 0; i < path.Length; i++)
            {
                if (node.ValueKind != JsonValueKind.Object) return BodyKeyState.Absent;
                var matches = node.EnumerateObject().Where(p => string.Equals(p.Name, path[i], StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count > 1) return BodyKeyState.Duplicate;
                if (matches.Count == 0) return BodyKeyState.Absent;
                if (i == path.Length - 1) return matches[0].Value.ValueKind == JsonValueKind.Null ? BodyKeyState.ExplicitNull : BodyKeyState.Present;
                node = matches[0].Value;
            }
            return BodyKeyState.Absent;
        }
        catch (JsonException) { return BodyKeyState.Absent; }
        finally { request.Body.Position = 0; }
    }

    /// <summary>Duplicate 時回 400 的驗證錯誤，鍵是重複出現的那條路徑。</summary>
    public static IActionResult DuplicateResult(ControllerBase c, params string[] path) =>
        ServiceResult.Invalid(string.Join(".", path), MessageRef.Of(MessageText.BodyKeyDuplicate)).ToActionResult(c);
}
