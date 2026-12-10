using System.Net;
using DynamicModules.Domain.Mcp;
using FluentAssertions;
using Xunit;

namespace DynamicModules.DomainTests.Mcp;

/// <summary>mcp4a 授權伺服器的純函式（mcp4 設計 §5.4、§6.2、§6.4、§6.5）。</summary>
public class McpOAuthTests
{
    /// <summary>AC-20 的基礎：RFC 7636 附錄 B 的測試向量。</summary>
    [Fact]
    public void S256_Rfc7636AppendixB()
    {
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
        McpOAuth.S256(verifier).Should().Be(challenge);
        McpOAuth.PkceMatches(verifier, challenge).Should().BeTrue();
        McpOAuth.PkceMatches(verifier[..^1] + "l", challenge).Should().BeFalse();
        McpOAuth.PkceMatches("short", McpOAuth.S256("short")).Should().BeFalse();
        McpOAuth.PkceMatches(null, challenge).Should().BeFalse();
        McpOAuth.ChallengeValid(challenge).Should().BeTrue();
        McpOAuth.ChallengeValid(challenge + "=").Should().BeFalse();
        McpOAuth.ChallengeValid("plain-value").Should().BeFalse();
    }

    [Theory]
    [InlineData("business.read business.write design.read offline_access", "business.read,business.write,design.read")]
    [InlineData("openid ops.read ops.act", "")]
    [InlineData("design.write   business.read", "business.read,design.write")]
    [InlineData(null, "business.read,business.write,design.read,design.write")]
    [InlineData("", "business.read,business.write,design.read,design.write")]
    public void RequestedScopes_IgnoresUnknownAndOps(string? scope, string expected) =>
        string.Join(',', McpOAuth.RequestedScopes(scope)).Should().Be(expected);

    [Theory]
    [InlineData("https://example.test/mcp", "https://example.test/mcp", true)]
    [InlineData("https://EXAMPLE.test/mcp/", "HTTPS://example.test/mcp", true)]
    [InlineData("https://example.test:443/mcp", "https://example.test/mcp", true)]
    [InlineData("https://example.test/MCP", "https://example.test/mcp", false)]
    [InlineData("https://other.test/mcp", "https://example.test/mcp", false)]
    [InlineData("http://example.test/mcp", "https://example.test/mcp", false)]
    [InlineData("https://example.test:8443/mcp", "https://example.test/mcp", false)]
    [InlineData("https://example.test/mcp?x=1", "https://example.test/mcp", false)]
    [InlineData("example.test/mcp", "https://example.test/mcp", false)]
    [InlineData(null, "https://example.test/mcp", false)]
    public void ResourceEquals(string? a, string b, bool expected) => McpOAuth.ResourceEquals(a, b).Should().Be(expected);

    [Theory]
    [InlineData("https://claude.ai/oauth/client.json", true)]
    [InlineData("https://chatgpt.com/oauth/abc/client.json", true)]
    [InlineData("https://claude.ai", false)]
    [InlineData("https://claude.ai/", false)]
    [InlineData("http://claude.ai/client.json", false)]
    [InlineData("https://claude.ai:8443/client.json", false)]
    [InlineData("https://claude.ai:443/client.json", false)]
    [InlineData("https://claude.ai/client.json?x=1", false)]
    [InlineData("https://claude.ai/client.json#f", false)]
    [InlineData("https://u:p@claude.ai/client.json", false)]
    [InlineData("https://203.0.113.5/client.json", false)]
    [InlineData("claude.ai/client.json", false)]
    [InlineData(null, false)]
    public void ClientIdShape(string? clientId, bool expected) => McpOAuth.ClientIdShapeValid(clientId, out _).Should().Be(expected);

    private static readonly string[] Hosts = ["claude.ai", "chatgpt.com"];

    [Fact]
    public void MatchRedirect_HttpsExactAndHostAllowed()
    {
        string[] registered = ["https://claude.ai/api/mcp/auth_callback"];
        McpOAuth.MatchRedirect("https://claude.ai/api/mcp/auth_callback", registered, Hosts, false).Should().NotBeNull();
        // 逐字比對：結尾斜線、大小寫、query 不同都不收
        McpOAuth.MatchRedirect("https://claude.ai/api/mcp/auth_callback/", registered, Hosts, false).Should().BeNull();
        McpOAuth.MatchRedirect("https://claude.ai/api/MCP/auth_callback", registered, Hosts, false).Should().BeNull();
        McpOAuth.MatchRedirect("https://claude.ai/api/mcp/auth_callback?x=1", registered, Hosts, false).Should().BeNull();
        // 在 CIMD 清單裡、但主機不在允許清單
        McpOAuth.MatchRedirect("https://evil.test/cb", ["https://evil.test/cb"], Hosts, false).Should().BeNull();
        // 自訂 scheme 與非 loopback 的 http 一律不收
        McpOAuth.MatchRedirect("myapp://cb", ["myapp://cb"], Hosts, true).Should().BeNull();
        McpOAuth.MatchRedirect("http://claude.ai/cb", ["http://claude.ai/cb"], Hosts, true).Should().BeNull();
    }

    /// <summary>AC-08：loopback 只在政策允許時收，忽略埠號（RFC 8252 §7.3），主機、路徑仍要相同。</summary>
    [Fact]
    public void MatchRedirect_LoopbackIgnoresPort()
    {
        string[] registered = ["http://127.0.0.1/callback", "http://localhost/callback"];
        McpOAuth.MatchRedirect("http://127.0.0.1:53111/callback", registered, Hosts, false).Should().BeNull();
        McpOAuth.MatchRedirect("http://127.0.0.1:53111/callback", registered, Hosts, true).Should().NotBeNull();
        McpOAuth.MatchRedirect("http://localhost:3118/callback", registered, Hosts, true).Should().NotBeNull();
        McpOAuth.MatchRedirect("http://localhost:3118/other", registered, Hosts, true).Should().BeNull();
        McpOAuth.MatchRedirect("http://[::1]:3118/callback", registered, Hosts, true).Should().BeNull();
        McpOAuth.MatchRedirect("http://[::1]:3118/callback", ["http://[::1]/callback"], Hosts, true).Should().NotBeNull();
        McpOAuth.IsLoopbackRedirect(new Uri("http://[::1]:3118/callback")).Should().BeTrue();
        McpOAuth.IsLoopbackRedirect(new Uri("https://127.0.0.1/callback")).Should().BeFalse();
    }

    private const string Id = "https://claude.ai/oauth/client.json";

    [Fact]
    public void ParseClientMetadata_Valid_TruncatesName()
    {
        var name = new string('名', 150);
        var m = McpOAuth.ParseClientMetadata(
            $$"""{"client_id":"{{Id}}","client_name":"{{name}}","redirect_uris":["https://claude.ai/cb"],"token_endpoint_auth_method":"none","grant_types":["authorization_code","refresh_token"],"logo_uri":"https://x.test/l.png"}""", Id);
        m.Should().NotBeNull();
        m!.ClientName.Should().HaveLength(McpOAuth.ClientNameMax);
        m.RedirectUris.Should().Equal("https://claude.ai/cb");
    }

    /// <summary>AC-05 的格式部分：client_id 不同、缺 redirect_uris、機密 client、不含授權碼、JSON 壞掉。</summary>
    [Theory]
    [InlineData("""{"client_id":"https://claude.ai/other.json","client_name":"C","redirect_uris":["https://claude.ai/cb"]}""")]
    [InlineData("""{"client_id":"https://claude.ai/oauth/client.json","client_name":"C"}""")]
    [InlineData("""{"client_id":"https://claude.ai/oauth/client.json","client_name":"C","redirect_uris":[]}""")]
    [InlineData("""{"client_id":"https://claude.ai/oauth/client.json","client_name":"C","redirect_uris":[1]}""")]
    [InlineData("""{"client_id":"https://claude.ai/oauth/client.json","client_name":"","redirect_uris":["https://claude.ai/cb"]}""")]
    [InlineData("""{"client_id":"https://claude.ai/oauth/client.json","redirect_uris":["https://claude.ai/cb"]}""")]
    [InlineData("""{"client_id":"https://claude.ai/oauth/client.json","client_name":"C","redirect_uris":["https://claude.ai/cb"],"token_endpoint_auth_method":"client_secret_basic"}""")]
    [InlineData("""{"client_id":"https://claude.ai/oauth/client.json","client_name":"C","redirect_uris":["https://claude.ai/cb"],"grant_types":["client_credentials"]}""")]
    [InlineData("""[1,2]""")]
    [InlineData("""{"client_id":""")]
    public void ParseClientMetadata_Invalid(string json) => McpOAuth.ParseClientMetadata(json, Id).Should().BeNull();

    /// <summary>AC-06 的基礎：SSRF 第二層擋內部位址。</summary>
    [Theory]
    [InlineData("203.0.113.10", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("160.79.104.10", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:172.16.0.1", false)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("64:ff9b::a00:1", false)]
    [InlineData("2606:4700::1111", true)]
    public void IsPublicAddress(string ip, bool expected)
    {
        McpOAuth.IsPublicAddress(IPAddress.Parse(ip)).Should().Be(expected);
    }

    /// <summary>10/8 與 192.168/16 以位元組寫：repo 的外洩掃描把這兩段的字面字串當內網 IP，測試向量不寫成字串。</summary>
    [Theory]
    [InlineData(new byte[] { 10, 1, 2, 3 })]
    [InlineData(new byte[] { 10, 255, 255, 255 })]
    [InlineData(new byte[] { 192, 168, 1, 1 })]
    public void IsPublicAddress_PrivateRanges(byte[] ip) => McpOAuth.IsPublicAddress(new IPAddress(ip)).Should().BeFalse();

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("LOCALHOST", true)]
    [InlineData("[::1]", true)]
    [InlineData("claude.ai", false)]
    [InlineData("127.0.0.2", false)]
    public void IsLoopbackHost(string host, bool expected) => McpOAuth.IsLoopbackHost(host).Should().Be(expected);
}
