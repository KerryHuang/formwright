using System.Text;
using DynamicModules.WebAPI.Controllers.v3.Dynamic;
using FluentAssertions;
using Microsoft.AspNetCore.Http;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>複審 H2：重讀本文依 charset 解碼；不支援的 charset、解不開或不是 JSON 的本文回 Unreadable，不當成鍵省略。</summary>
public sealed class ExplicitNullBodyTests
{
    private static HttpRequest Request(byte[] body, string? contentType)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(body);
        ctx.Request.ContentType = contentType;
        return ctx.Request;
    }

    [Theory]
    [InlineData("""{"a":{"b":null}}""", "application/json", BodyKeyState.ExplicitNull)]
    [InlineData("""{"a":{"b":1}}""", "application/json; charset=utf-8", BodyKeyState.Present)]
    [InlineData("""{"a":{}}""", "application/json", BodyKeyState.Absent)]
    [InlineData("""{"a":{"b":1,"B":1}}""", "application/json", BodyKeyState.Duplicate)]
    [InlineData("""{"a":{"b":1},"A":{"b":1}}""", "application/json", BodyKeyState.Duplicate)]
    [InlineData("""{"a":""", "application/json", BodyKeyState.Unreadable)]
    public async Task Utf8(string json, string contentType, BodyKeyState expected) =>
        (await ExplicitNullBody.ReadAsync(Request(Encoding.UTF8.GetBytes(json), contentType), "a", "b")).Should().Be(expected);

    [Theory]
    [InlineData("""{"a":{"b":null}}""", BodyKeyState.ExplicitNull)]
    [InlineData("""{"a":{"b":1,"B":1}}""", BodyKeyState.Duplicate)]
    [InlineData("""{"a":{"b":1}}""", BodyKeyState.Present)]
    public async Task Utf16(string json, BodyKeyState expected) =>
        (await ExplicitNullBody.ReadAsync(Request(Encoding.Unicode.GetBytes(json), "application/json; charset=utf-16"), "a", "b")).Should().Be(expected);

    [Fact]
    public async Task Utf16Body_SentAsUtf8_Unreadable() =>
        (await ExplicitNullBody.ReadAsync(Request(Encoding.Unicode.GetBytes("""{"a":{"b":null}}"""), "application/json"), "a", "b"))
            .Should().Be(BodyKeyState.Unreadable);

    [Theory]
    [InlineData("application/json; charset=iso-8859-1")]
    [InlineData("application/json; charset=no-such-charset")]
    [InlineData("not a media type")]
    public async Task UnsupportedCharset_Unreadable(string contentType) =>
        (await ExplicitNullBody.ReadAsync(Request(Encoding.UTF8.GetBytes("""{"a":{"b":null}}"""), contentType), "a", "b"))
            .Should().Be(BodyKeyState.Unreadable);

    [Fact]
    public async Task Utf16_OddByteCount_Unreadable() =>
        (await ExplicitNullBody.ReadAsync(Request([.. Encoding.Unicode.GetBytes("""{"a":{"b":null}}"""), 0x7B], "application/json; charset=utf-16"), "a", "b"))
            .Should().Be(BodyKeyState.Unreadable);
}
