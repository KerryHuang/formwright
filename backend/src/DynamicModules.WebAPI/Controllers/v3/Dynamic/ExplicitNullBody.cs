using System.Text;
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

/// <summary>
/// 請求本文沿 path 走到最後一個鍵的結果：Duplicate＝路徑上某層有大小寫不分的同名鍵（複審 G3）；
/// Unreadable＝本文無法重讀、charset 不支援或不是合法 JSON（複審 H2：不能當成鍵省略）。
/// </summary>
public enum BodyKeyState { Absent, Present, ExplicitNull, Duplicate, Unreadable }

public static class ExplicitNullBody
{
    /// <summary>
    /// 請求本文（JSON）沿著 path 走到最後一個鍵的狀態。鍵名比對不分大小寫（同 MVC 繫結）。
    /// 依 Content-Type 的 charset 解碼，與 MVC 的 SystemTextJsonInputFormatter 一樣只收 UTF-8（沒寫 charset 時）與 UTF-16（複審 H2）。
    /// 路徑上任一層（含最後一層）有大小寫不分的重複鍵回 Duplicate：重複時偵測和 MVC 繫結可能取到不同的值，呼叫端要拒絕（複審 G3）。
    /// </summary>
    public static async Task<BodyKeyState> ReadAsync(Microsoft.AspNetCore.Http.HttpRequest request, params string[] path)
    {
        if (!request.Body.CanSeek || EncodingOf(request.ContentType) is not { } encoding) return BodyKeyState.Unreadable;
        request.Body.Position = 0;
        try
        {
            await using var transcoded = encoding.CodePage == Encoding.UTF8.CodePage
                ? null
                : Encoding.CreateTranscodingStream(request.Body, encoding, Encoding.UTF8, leaveOpen: true);
            using var doc = await JsonDocument.ParseAsync(transcoded ?? request.Body);
            var node = doc.RootElement;
            for (var i = 0; i < path.Length; i++)
            {
                if (node.ValueKind != JsonValueKind.Object) return BodyKeyState.Absent;
                JsonElement? found = null;
                foreach (var p in node.EnumerateObject())
                {
                    if (!string.Equals(p.Name, path[i], StringComparison.OrdinalIgnoreCase)) continue;
                    if (found is not null) return BodyKeyState.Duplicate;   // 第二個同名鍵就停
                    found = p.Value;
                }
                if (found is not { } value) return BodyKeyState.Absent;
                if (i == path.Length - 1) return value.ValueKind == JsonValueKind.Null ? BodyKeyState.ExplicitNull : BodyKeyState.Present;
                node = value;
            }
            return BodyKeyState.Absent;
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException) { return BodyKeyState.Unreadable; }
        finally { request.Body.Position = 0; }
    }

    /// <summary>沒寫 charset 是 UTF-8；寫了只認 UTF-8 與 UTF-16（little endian），其餘回 null（同 MVC 的 SupportedEncodings）。</summary>
    private static Encoding? EncodingOf(string? contentType)
    {
        if (!Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var media)) return null;
        var charset = media.Charset.HasValue ? media.Charset.Value!.Trim('"') : null;
        if (string.IsNullOrEmpty(charset)) return Encoding.UTF8;
        try
        {
            var e = Encoding.GetEncoding(charset);
            return e.WebName == Encoding.UTF8.WebName ? Encoding.UTF8
                : e.WebName == Encoding.Unicode.WebName ? new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true)
                : null;
        }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Duplicate、Unreadable 時回 400 的驗證錯誤（鍵是那條路徑），其餘回 null 讓呼叫端繼續。</summary>
    public static IActionResult? Reject(BodyKeyState state, ControllerBase c, params string[] path) => state switch
    {
        BodyKeyState.Duplicate => ServiceResult.Invalid(string.Join(".", path), MessageRef.Of(MessageText.BodyKeyDuplicate)).ToActionResult(c),
        BodyKeyState.Unreadable => ServiceResult.Invalid(string.Join(".", path), MessageRef.Of(MessageText.BodyUnreadable)).ToActionResult(c),
        _ => null,
    };
}
