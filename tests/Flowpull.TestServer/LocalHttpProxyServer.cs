using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Flowpull.TestServer;

/// <summary>
/// Minimal forward HTTP proxy server for testing per-download HTTP proxy routing and Basic auth.
/// </summary>
public sealed class LocalHttpProxyServer : IAsyncDisposable
{
    private readonly string? _expectedUsername;
    private readonly string? _expectedPassword;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentBag<Task> _tasks = [];

    private int _proxiedRequestCount;
    private int _rejectedAuthCount;

    public LocalHttpProxyServer(string? expectedUsername = null, string? expectedPassword = null)
    {
        _expectedUsername = expectedUsername;
        _expectedPassword = expectedPassword;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public string Host => "127.0.0.1";
    public int Port { get; }
    public int ProxiedRequestCount => Volatile.Read(ref _proxiedRequestCount);
    public int RejectedAuthCount => Volatile.Read(ref _rejectedAuthCount);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            client.NoDelay = true;
            _tasks.Add(Task.Run(() => HandleClientAsync(client)));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        await using (NetworkStream clientStream = client.GetStream())
        {
            try
            {
                var headerBytes = await ReadHeaderBlockAsync(clientStream, _cts.Token).ConfigureAwait(false);
                if (headerBytes is null)
                {
                    return;
                }

                string raw = Encoding.ASCII.GetString(headerBytes);
                string[] lines = raw.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                {
                    return;
                }

                string[] reqParts = lines[0].Split(' ');
                if (reqParts.Length < 3)
                {
                    return;
                }

                string method = reqParts[0];
                string target = reqParts[1];
                string version = reqParts[2];

                var headers = new List<(string Name, string Value)>();
                string? proxyAuth = null;
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon <= 0)
                    {
                        continue;
                    }

                    string name = lines[i][..colon].Trim();
                    string value = lines[i][(colon + 1)..].Trim();
                    if (name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
                    {
                        proxyAuth = value;
                    }
                    else if (!name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase))
                    {
                        headers.Add((name, value));
                    }
                }

                if (!ValidateAuth(proxyAuth))
                {
                    Interlocked.Increment(ref _rejectedAuthCount);
                    byte[] resp407 = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"Flowpull\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await clientStream.WriteAsync(resp407, _cts.Token).ConfigureAwait(false);
                    return;
                }

                Interlocked.Increment(ref _proxiedRequestCount);

                if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    string[] hostPort = target.Split(':');
                    string destHost = hostPort[0];
                    int destPort = int.Parse(hostPort[1]);
                    using var upstream = new TcpClient();
                    await upstream.ConnectAsync(destHost, destPort, _cts.Token).ConfigureAwait(false);
                    await using NetworkStream upstreamStream = upstream.GetStream();
                    byte[] established = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                    await clientStream.WriteAsync(established, _cts.Token).ConfigureAwait(false);
                    await Task.WhenAll(
                        clientStream.CopyToAsync(upstreamStream, _cts.Token),
                        upstreamStream.CopyToAsync(clientStream, _cts.Token)).ConfigureAwait(false);
                    return;
                }

                var targetUri = new Uri(target);
                using var serverClient = new TcpClient();
                await serverClient.ConnectAsync(targetUri.Host, targetUri.Port, _cts.Token).ConfigureAwait(false);
                await using NetworkStream serverStream = serverClient.GetStream();

                var forward = new StringBuilder();
                forward.Append($"{method} {targetUri.PathAndQuery} {version}\r\n");
                foreach (var (name, value) in headers)
                {
                    forward.Append($"{name}: {value}\r\n");
                }

                forward.Append("\r\n");
                await serverStream.WriteAsync(Encoding.ASCII.GetBytes(forward.ToString()), _cts.Token).ConfigureAwait(false);
                await serverStream.FlushAsync(_cts.Token).ConfigureAwait(false);

                await serverStream.CopyToAsync(clientStream, _cts.Token).ConfigureAwait(false);
                await clientStream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private bool ValidateAuth(string? headerValue)
    {
        if (string.IsNullOrEmpty(_expectedUsername))
        {
            return true;
        }

        if (string.IsNullOrEmpty(headerValue) || !headerValue.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(headerValue[6..].Trim()));
            return decoded == $"{_expectedUsername}:{_expectedPassword ?? string.Empty}";
        }
        catch
        {
            return false;
        }
    }

    private static async Task<byte[]?> ReadHeaderBlockAsync(NetworkStream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[1];
        int match = 0;
        while (ms.Length < 16_384)
        {
            int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0)
            {
                return null;
            }

            byte b = buf[0];
            ms.WriteByte(b);
            match = match switch
            {
                0 => b == '\r' ? 1 : 0,
                1 => b == '\n' ? 2 : (b == '\r' ? 1 : 0),
                2 => b == '\r' ? 3 : 0,
                3 => b == '\n' ? 4 : (b == '\r' ? 1 : 0),
                _ => 0
            };

            if (match == 4)
            {
                return ms.ToArray();
            }
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }

        _cts.Dispose();
    }
}
