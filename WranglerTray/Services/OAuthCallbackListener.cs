using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WranglerTray.Services;

internal sealed class OAuthCallbackListener(Uri redirectUri)
{
    internal Uri RedirectUri => redirectUri;

    public async Task<Uri> AuthorizeAsync(Uri authorizationUri, string state, Action<Uri> openBrowser,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var listener = new TcpListener(IPAddress.Loopback, redirectUri.Port) { ExclusiveAddressUse = true };
        try
        {
            try
            {
                listener.Start(1);
                if (redirectUri.Port == 0)
                    redirectUri = new UriBuilder(redirectUri) { Port = ((IPEndPoint)listener.LocalEndpoint).Port }.Uri;
            }
            catch (SocketException)
            {
                throw new InvalidOperationException(
                    $"Cannot listen for Cloudflare sign-in on 127.0.0.1:{redirectUri.Port}. The port may be in use or blocked. Close the other app and try again.");
            }
            openBrowser(authorizationUri);
            while (true)
            {
                using var connection = await listener.AcceptTcpClientAsync(timeout.Token).ConfigureAwait(false);
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    var stream = connection.GetStream();
                    var callback = await ReadCallbackAsync(stream, requestTimeout.Token).ConfigureAwait(false);
                    bool valid = callback != null && CloudflareOAuthClient.IsExpectedCallback(callback, redirectUri, state);
                    try
                    {
                        await ReplyAsync(stream, valid, requestTimeout.Token).ConfigureAwait(false);
                    }
                    catch (IOException ex) when (valid)
                    {
                        App.LogError("OAuthCallbackReply", ex);
                    }
                    if (valid) return callback!;
                }
                catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
                {
                    // A stalled local connection must not consume the whole sign-in attempt.
                }
                catch (IOException)
                {
                    // Browsers may close speculative connections without sending a request.
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Cloudflare sign-in timed out. Try signing in again.");
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task<Uri?> ReadCallbackAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (read == 0) return null;
            length += read;
            string request = Encoding.ASCII.GetString(buffer, 0, length);
            int end = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) continue;
            var lines = request[..end].Split("\r\n");
            var start = lines[0].Split(' ');
            if (start.Length != 3 || start[0] != "GET" || start[2] != "HTTP/1.1" ||
                !start[1].StartsWith('/') || start[1].StartsWith("//"))
                return null;
            var hosts = lines.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (hosts.Length != 1 || !string.Equals(hosts[0][5..].Trim(), redirectUri.Authority, StringComparison.OrdinalIgnoreCase))
                return null;
            return Uri.TryCreate(redirectUri, start[1], out var callback) ? callback : null;
        }
        return null;
    }

    private static Task ReplyAsync(NetworkStream stream, bool valid, CancellationToken cancellationToken)
    {
        string body = valid ? "Sign-in response received. You can return to Wrangler Tray."
            : "This is not a valid pending Wrangler Tray sign-in request.";
        string response = $"HTTP/1.1 {(valid ? "200 OK" : "400 Bad Request")}\r\n" +
            $"Content-Type: text/plain; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
            "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n" + body;
        return stream.WriteAsync(Encoding.UTF8.GetBytes(response), cancellationToken).AsTask();
    }
}
