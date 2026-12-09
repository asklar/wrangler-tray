using System.Net;
using System.Net.Sockets;
using WranglerTray.Services;
using Xunit;

namespace WranglerTray.Tests;

public sealed class OAuthCallbackListenerTests
{
    [Fact]
    public async Task OccupiedPortFailsBeforeOpeningBrowser()
    {
        var reservation = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        reservation.Start();
        try
        {
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            var flow = new OAuthCallbackListener(new Uri($"http://127.0.0.1:{port}/oauth/callback"));
            int browserCalls = 0;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => flow.AuthorizeAsync(
                new Uri("https://example.invalid/authorize"), "pending-state", _ => browserCalls++, CancellationToken.None));
            Assert.Contains(port.ToString(), error.Message);
            Assert.Equal(0, browserCalls);
        }
        finally
        {
            reservation.Stop();
        }
    }

    [Theory]
    [InlineData("state")]
    [InlineData("path")]
    [InlineData("host")]
    [InlineData("duplicate-state")]
    [InlineData("duplicate-code")]
    public async Task ListenerRejectsUnrelatedRequestsAndStillAcceptsThePendingCallback(string invalidPart)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        var flow = new OAuthCallbackListener(new Uri("http://127.0.0.1:0/oauth/callback"));
        int browserCalls = 0;
        var pending = flow.AuthorizeAsync(new Uri("https://example.invalid/authorize"), "pending-state",
            _ => browserCalls++, cancellation.Token);
        var validUri = new Uri(flow.RedirectUri, "?code=test-code&state=pending-state");
        var invalidUri = invalidPart switch
        {
            "state" => new Uri(flow.RedirectUri, "?code=test-code&state=wrong"),
            "path" => new Uri(flow.RedirectUri, "/other?code=test-code&state=pending-state"),
            "duplicate-state" => new Uri(flow.RedirectUri, "?code=test-code&state=pending-state&state=wrong"),
            "duplicate-code" => new Uri(flow.RedirectUri, "?code=test-code&code=other&state=pending-state"),
            _ => validUri
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, invalidUri);
        if (invalidPart == "host") request.Headers.Host = "example.invalid";
        using var invalidResponse = await http.SendAsync(request, cancellation.Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
        Assert.False(pending.IsCompleted);
        using var response = await http.GetAsync(validUri, cancellation.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(validUri, await pending);
        Assert.Equal(1, browserCalls);
        Assert.True(response.Headers.CacheControl?.NoStore);
        string body = await response.Content.ReadAsStringAsync(cancellation.Token);
        Assert.DoesNotContain("test-code", body);
        Assert.DoesNotContain("pending-state", body);
    }

    [Fact]
    public async Task CancellationClosesTheListenerAndReleasesItsPort()
    {
        using var cancellation = new CancellationTokenSource();
        var flow = new OAuthCallbackListener(new Uri("http://127.0.0.1:0/oauth/callback"));
        var pending = flow.AuthorizeAsync(new Uri("https://example.invalid/authorize"), "pending-state", _ => { }, cancellation.Token);
        int port = flow.RedirectUri.Port;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        var replacement = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try { replacement.Start(); }
        finally { replacement.Stop(); }
    }

    [Fact]
    public async Task BrowserLaunchFailureReleasesTheListener()
    {
        var flow = new OAuthCallbackListener(new Uri("http://127.0.0.1:0/oauth/callback"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => flow.AuthorizeAsync(
            new Uri("https://example.invalid/authorize"), "pending-state",
            _ => throw new InvalidOperationException("Simulated browser launch failure."), CancellationToken.None));
        var replacement = new TcpListener(IPAddress.Loopback, flow.RedirectUri.Port) { ExclusiveAddressUse = true };
        try { replacement.Start(); }
        finally { replacement.Stop(); }
    }
}
