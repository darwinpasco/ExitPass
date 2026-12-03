using System.Net;
using System.Net.Sockets;
using System.Text;
using ExitPass.PaymentOrchestrator.Infrastructure.Providers;
using Xunit;

namespace ExitPass.PaymentOrchestrator.UnitTests.Infrastructure.Providers;

public sealed class ProviderApiHttpMessageHandlerTests
{
    [Fact]
    public async Task SendAsync_WhenFirstHopReturnsRedirect_ReturnsRedirectWithoutResolvingDestination()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var served = ServeRedirectAsync(listener);
        using var handler = new ProviderApiHttpMessageHandler();
        using var client = new HttpClient(handler);

        using var response = await client.GetAsync(
            $"http://127.0.0.1:{endpoint.Port}/provider-create",
            CancellationToken.None);
        await served;

        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("http://redirect-destination.invalid/provider", response.Headers.Location?.AbsoluteUri);
    }

    private static async Task ServeRedirectAsync(TcpListener listener)
    {
        using var connection = await listener.AcceptTcpClientAsync();
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
        {
        }

        var response = Encoding.ASCII.GetBytes(
            "HTTP/1.1 302 Found\r\n" +
            "Location: http://redirect-destination.invalid/provider\r\n" +
            "Content-Length: 0\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(response);
        await stream.FlushAsync();
    }
}
