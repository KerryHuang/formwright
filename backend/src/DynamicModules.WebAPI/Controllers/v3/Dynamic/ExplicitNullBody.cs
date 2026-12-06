using System.Text.Json;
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

public static class ExplicitNullBody
{
    /// <summary>請求本文（JSON）沿著 path 走到最後一個鍵，該鍵存在而且值是 null。鍵名比對不分大小寫（同 MVC 繫結）；本文不是 JSON 時回 false。</summary>
    public static async Task<bool> IsExplicitNullAsync(Microsoft.AspNetCore.Http.HttpRequest request, params string[] path)
    {
        if (!request.Body.CanSeek) return false;
        request.Body.Position = 0;
        try
        {
            using var doc = await JsonDocument.ParseAsync(request.Body);
            var node = doc.RootElement;
            for (var i = 0; i < path.Length; i++)
            {
                if (node.ValueKind != JsonValueKind.Object) return false;
                var found = node.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, path[i], StringComparison.OrdinalIgnoreCase));
                if (found.Value.ValueKind == JsonValueKind.Undefined) return false;
                if (i == path.Length - 1) return found.Value.ValueKind == JsonValueKind.Null;
                node = found.Value;
            }
            return false;
        }
        catch (JsonException) { return false; }
        finally { request.Body.Position = 0; }
    }
}
