using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Flowpull.TestServer;

/// <summary>
/// Minimal RFC 1928 / RFC 1929 SOCKS5 proxy server supporting no-auth and username/password auth.
/// </summary>
public sealed class LocalSocks5ProxyServer : IAsyncDisposable
{
    private readonly string? _expectedUsername;
    private readonly string? _expectedPassword;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentBag<Task> _tasks = [];

    private int _proxiedConnectionCount;
    private int _rejectedAuthCount;

    public LocalSocks5ProxyServer(string? expectedUsername = null, string? expectedPassword = null)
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
    public int ProxiedConnectionCount => Volatile.Read(ref _proxiedConnectionCount);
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
        await using (NetworkStream stream = client.GetStream())
        {
            try
            {
                // 1. Greeting: VER, NMETHODS, METHODS...
                byte[] greet = new byte[2];
                if (!await ReadExactAsync(stream, greet, _cts.Token).ConfigureAwait(false) || greet[0] != 0x05)
                {
                    return;
                }

                byte[] methods = new byte[greet[1]];
                if (!await ReadExactAsync(stream, methods, _cts.Token).ConfigureAwait(false))
                {
                    return;
                }

                bool requireAuth = !string.IsNullOrEmpty(_expectedUsername);
                byte chosenMethod = requireAuth ? (byte)0x02 : (byte)0x00;
                if (!methods.Contains(chosenMethod))
                {
                    await stream.WriteAsync(new byte[] { 0x05, 0xFF }, _cts.Token).ConfigureAwait(false);
                    return;
                }

                await stream.WriteAsync(new byte[] { 0x05, chosenMethod }, _cts.Token).ConfigureAwait(false);

                // 2. RFC 1929 Username/Password authentication if required.
                if (requireAuth)
                {
                    byte[] authVerLen = new byte[2];
                    if (!await ReadExactAsync(stream, authVerLen, _cts.Token).ConfigureAwait(false) || authVerLen[0] != 0x01)
                    {
                        return;
                    }

                    byte[] userBytes = new byte[authVerLen[1]];
                    if (!await ReadExactAsync(stream, userBytes, _cts.Token).ConfigureAwait(false))
                    {
                        return;
                    }

                    byte[] passLenBuf = new byte[1];
                    if (!await ReadExactAsync(stream, passLenBuf, _cts.Token).ConfigureAwait(false))
                    {
                        return;
                    }

                    byte[] passBytes = new byte[passLenBuf[0]];
                    if (!await ReadExactAsync(stream, passBytes, _cts.Token).ConfigureAwait(false))
                    {
                        return;
                    }

                    string user = Encoding.UTF8.GetString(userBytes);
                    string pass = Encoding.UTF8.GetString(passBytes);
                    if (user != _expectedUsername || pass != (_expectedPassword ?? string.Empty))
                    {
                        Interlocked.Increment(ref _rejectedAuthCount);
                        await stream.WriteAsync(new byte[] { 0x01, 0x01 }, _cts.Token).ConfigureAwait(false);
                        return;
                    }

                    await stream.WriteAsync(new byte[] { 0x01, 0x00 }, _cts.Token).ConfigureAwait(false);
                }

                // 3. CONNECT request: VER, CMD, RSV, ATYP, DST.ADDR, DST.PORT
                byte[] reqHeader = new byte[4];
                if (!await ReadExactAsync(stream, reqHeader, _cts.Token).ConfigureAwait(false) || reqHeader[0] != 0x05 || reqHeader[1] != 0x01)
                {
                    await stream.WriteAsync(new byte[] { 0x05, 0x07, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, _cts.Token).ConfigureAwait(false);
                    return;
                }

                string destHost;
                switch (reqHeader[3])
                {
                    case 0x01: // IPv4
                        byte[] ipv4 = new byte[4];
                        if (!await ReadExactAsync(stream, ipv4, _cts.Token).ConfigureAwait(false))
                        {
                            return;
                        }

                        destHost = new IPAddress(ipv4).ToString();
                        break;

                    case 0x03: // Domain
                        byte[] domLen = new byte[1];
                        if (!await ReadExactAsync(stream, domLen, _cts.Token).ConfigureAwait(false))
                        {
                            return;
                        }

                        byte[] dom = new byte[domLen[0]];
                        if (!await ReadExactAsync(stream, dom, _cts.Token).ConfigureAwait(false))
                        {
                            return;
                        }

                        destHost = Encoding.ASCII.GetString(dom);
                        break;

                    case 0x04: // IPv6
                        byte[] ipv6 = new byte[16];
                        if (!await ReadExactAsync(stream, ipv6, _cts.Token).ConfigureAwait(false))
                        {
                            return;
                        }

                        destHost = new IPAddress(ipv6).ToString();
                        break;

                    default:
                        await stream.WriteAsync(new byte[] { 0x05, 0x08, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, _cts.Token).ConfigureAwait(false);
                        return;
                }

                byte[] portBuf = new byte[2];
                if (!await ReadExactAsync(stream, portBuf, _cts.Token).ConfigureAwait(false))
                {
                    return;
                }

                int destPort = BinaryPrimitives.ReadUInt16BigEndian(portBuf);

                using var upstream = new TcpClient();
                upstream.NoDelay = true;
                await upstream.ConnectAsync(destHost, destPort, _cts.Token).ConfigureAwait(false);
                await using NetworkStream upstreamStream = upstream.GetStream();

                Interlocked.Increment(ref _proxiedConnectionCount);

                await stream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 0 }, _cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);

                Task c2s = RelayAsync(stream, upstreamStream, _cts.Token);
                Task s2c = RelayAsync(upstreamStream, stream, _cts.Token);
                await Task.WhenAny(c2s, s2c).ConfigureAwait(false);
                try
                {
                    await Task.WhenAll(c2s, s2c).WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            catch
            {
            }
        }
    }

    private static async Task RelayAsync(Stream src, Stream dst, CancellationToken ct)
    {
        try
        {
            await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            await dst.FlushAsync(ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return false;
            }

            offset += n;
        }

        return true;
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
