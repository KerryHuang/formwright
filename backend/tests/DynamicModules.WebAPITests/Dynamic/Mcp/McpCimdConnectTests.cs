using System.Net;
using System.Net.Sockets;
using System.Text;
using DynamicModules.WebAPI.Mcp;
using FluentAssertions;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary>
/// CIMD 抓取的實際連線 handler（mcp4 設計 §6.5、§14.3 I-05）：只連到事先檢查過的位址，不再自己查 DNS（防 DNS rebinding）；
/// 沒有檢查過的位址就不連。用本機 listener 當對方：主機名稱是解析不到的 <c>.invalid</c>，連得上就證明走的是檢查過的位址。
/// </summary>
public class McpCimdConnectTests
{
    private static async Task<int> ServeOnceAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var buffer = new byte[4096];
        _ = await stream.ReadAsync(buffer);
        var body = "{}";
        var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
        return 1;
    }

    [Fact]
    public async Task ConnectsOnlyToVettedAddress_NotDns()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accepted = ServeOnceAsync(listener);
            using var http = new HttpClient(HttpMcpClientMetadataSource.CreateHandler());
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://cimd-host.invalid:{port}/client.json");
            request.Options.Set(HttpMcpClientMetadataSource.VettedAddresses, [IPAddress.Loopback]);

            using var response = await http.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await accepted.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(1);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task NoVettedAddress_DoesNotConnect()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var http = new HttpClient(HttpMcpClientMetadataSource.CreateHandler());
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/client.json");

            var send = () => http.SendAsync(request);

            await send.Should().ThrowAsync<HttpRequestException>();
            listener.Pending().Should().BeFalse();
        }
        finally
        {
            listener.Stop();
        }
    }
}
