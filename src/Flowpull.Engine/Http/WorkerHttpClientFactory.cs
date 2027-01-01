using System.Net;
using Flowpull.Engine.Models;

namespace Flowpull.Engine.Http;

/// <summary>
/// Creates isolated <see cref="HttpClient"/> instances with dedicated TCP ownership and proxy wiring.
/// </summary>
internal static class WorkerHttpClientFactory
{
    public static HttpClient CreateClient(DownloadRequest request)
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ConnectTimeout = request.ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            EnableMultipleHttp2Connections = false
        };

        ConfigureProxy(handler, request.Proxy);

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
    }

    private static void ConfigureProxy(SocketsHttpHandler handler, ProxyConfig proxy)
    {
        proxy.Validate();

        switch (proxy.Mode)
        {
            case ProxyMode.Direct:
                handler.UseProxy = false;
                handler.Proxy = null;
                break;

            case ProxyMode.System:
                handler.UseProxy = true;
                handler.Proxy = WebRequest.GetSystemWebProxy();
                break;

            case ProxyMode.Http:
            case ProxyMode.Socks5:
                var webProxy = new WebProxy(proxy.ToProxyUri())
                {
                    BypassProxyOnLocal = false
                };

                if (proxy.HasCredentials)
                {
                    webProxy.Credentials = new NetworkCredential(proxy.Username, proxy.Password ?? string.Empty);
                }

                handler.UseProxy = true;
                handler.Proxy = webProxy;
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(proxy), proxy.Mode, "Unsupported proxy mode.");
        }
    }
}
