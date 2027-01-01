namespace Flowpull.Engine.Models;

/// <summary>
/// Per-download proxy routing mode.
/// </summary>
public enum ProxyMode
{
    Direct = 0,
    System = 1,
    Http = 2,
    Socks5 = 3
}
