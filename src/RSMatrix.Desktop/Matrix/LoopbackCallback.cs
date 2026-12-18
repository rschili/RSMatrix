using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RSMatrix.Desktop.Matrix;

/// <summary>
/// Listens on an ephemeral loopback port (<c>http://127.0.0.1:&lt;port&gt;/callback</c>) for an OAuth 2.0 browser redirect
/// (RFC 8252) and returns a small HTML confirmation page to the browser.
/// </summary>
public sealed class LoopbackCallback : IDisposable
{
    private const string CallbackPath = "/callback";
    private const int MaxRequestBytes = 16 * 1024;
    private static readonly byte[] SignInSuccessBody = BuildSuccessBody("Sign-in complete");
    private static readonly byte[] AccountCreatedSuccessBody = BuildSuccessBody("Account ready");

    private static byte[] BuildSuccessBody(string heading) => Encoding.UTF8.GetBytes($$$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <title>RSMatrix</title>
        <style>
        body{font-family:system-ui,-apple-system,sans-serif;display:grid;place-items:center;min-height:100vh;margin:0;color:#222;background:#f8f9fa}
        @media(prefers-color-scheme:dark){body{color:#e6e6e6;background:#1b1d21}}
        .card{text-align:center;padding:24px;max-width:420px}
        h1{font-size:1.3rem;margin:0 0 8px}
        p{margin:0;opacity:.8}
        </style>
        </head>
        <body><div class="card"><h1>{{{heading}}}</h1><p>You can close this tab and return to RSMatrix.</p></div></body>
        </html>
        """);

    private readonly TcpListener _listener;
    private readonly byte[] _successBody;
    private int _disposed;

    public LoopbackCallback(bool isAccountCreation = false)
    {
        _successBody = isAccountCreation ? AccountCreatedSuccessBody : SignInSuccessBody;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        RedirectUri = new Uri($"http://127.0.0.1:{port}{CallbackPath}");
    }

    /// <summary>The bound loopback redirect URI to pass to the OAuth authorization flow.</summary>
    public Uri RedirectUri { get; }

    /// <summary>Waits until the browser hits <see cref="RedirectUri"/> and returns the full callback URI including query parameters.</summary>
    public async Task<Uri> WaitForCallbackAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            await using var stream = client.GetStream();

            var requestTarget = await ReadRequestTargetAsync(stream, cancellationToken).ConfigureAwait(false);
            if (requestTarget == null)
                continue;

            if (!Uri.TryCreate(RedirectUri, requestTarget, out var fullUri) ||
                !string.Equals(fullUri.AbsolutePath, CallbackPath, StringComparison.Ordinal))
            {
                await WriteResponseAsync(stream, "404 Not Found", "text/plain; charset=utf-8", "Not found"u8.ToArray(), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", _successBody, cancellationToken)
                .ConfigureAwait(false);
            return fullUri;
        }
    }

    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        var total = new MemoryStream();
        while (total.Length < MaxRequestBytes)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            total.Write(buffer, 0, read);
            var text = Encoding.ASCII.GetString(total.GetBuffer(), 0, (int)total.Length);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal) || text.Contains("\n\n", StringComparison.Ordinal))
                break;
        }
        if (total.Length == 0)
            return null;

        var raw = Encoding.ASCII.GetString(total.GetBuffer(), 0, (int)total.Length);
        var lineEnd = raw.IndexOf('\n');
        var requestLine = (lineEnd >= 0 ? raw[..lineEnd] : raw).TrimEnd('\r');
        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !string.Equals(parts[0], "GET", StringComparison.OrdinalIgnoreCase))
            return null;
        return parts[1];
    }

    private static async Task WriteResponseAsync(NetworkStream stream, string status, string contentType, byte[] body,
        CancellationToken cancellationToken)
    {
        var header = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _listener.Stop();
    }
}
