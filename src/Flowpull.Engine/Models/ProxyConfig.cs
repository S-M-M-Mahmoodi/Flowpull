namespace Flowpull.Engine.Models;

/// <summary>
/// Immutable per-download proxy configuration.
/// </summary>
public sealed record ProxyConfig(
    ProxyMode Mode,
    string? Host = null,
    int Port = 0,
    string? Username = null,
    string? Password = null)
{
    public static ProxyConfig Direct { get; } = new(ProxyMode.Direct);

    public static ProxyConfig System { get; } = new(ProxyMode.System);

    public static ProxyConfig Http(string host, int port, string? username = null, string? password = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ValidatePort(port);
        return new ProxyConfig(ProxyMode.Http, host.Trim(), port, username, password);
    }

    public static ProxyConfig Socks5(string host, int port, string? username = null, string? password = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ValidatePort(port);
        return new ProxyConfig(ProxyMode.Socks5, host.Trim(), port, username, password);
    }

    public void Validate()
    {
        if (Mode is ProxyMode.Http or ProxyMode.Socks5)
        {
            if (string.IsNullOrWhiteSpace(Host))
            {
                throw new ArgumentException($"Proxy host is required when mode is {Mode}.", nameof(Host));
            }

            ValidatePort(Port);
        }
    }

    public Uri ToProxyUri()
    {
        Validate();
        string scheme = Mode switch
        {
            ProxyMode.Http => "http",
            ProxyMode.Socks5 => "socks5",
            _ => throw new InvalidOperationException($"Proxy mode {Mode} does not have a proxy URI.")
        };

        var builder = new UriBuilder(scheme, Host!, Port);
        return builder.Uri;
    }

    public bool HasCredentials => !string.IsNullOrEmpty(Username);

    private static void ValidatePort(int port)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "Proxy port must be between 1 and 65535.");
        }
    }
}
