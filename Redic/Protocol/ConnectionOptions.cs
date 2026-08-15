using System.Net;
using System.Net.Sockets;

namespace Redic.Protocol;

/// <summary>Everything <see cref="RespConnection"/> needs to reach and greet a server.</summary>
public sealed class ConnectionOptions
{
    public string Host { get; set; } = "127.0.0.1";

    public int Port { get; set; } = 6379;

    /// <summary>Unix domain socket path (<c>-s</c>); takes precedence over host/port when set.</summary>
    public string? UnixSocket { get; set; }

    public int Database { get; set; }

    public string? User { get; set; }

    public string? Password { get; set; }

    /// <summary><c>CLIENT SETNAME</c> value (<c>--name</c>).</summary>
    public string? ClientName { get; set; }

    /// <summary>Connect timeout in seconds; 0 or less means wait indefinitely.</summary>
    public double ConnectTimeout { get; set; }

    public bool UseTls { get; set; }

    public long StreamThreshold { get; set; } = RespReader.DefaultStreamThreshold;

    public EndPoint CreateEndPoint() => UnixSocket is not null
        ? new UnixDomainSocketEndPoint(UnixSocket)
        : new DnsEndPoint(Host, Port);

    /// <summary>How the server should be named in prompts and diagnostics.</summary>
    public string Describe() => UnixSocket is not null ? UnixSocket : $"{Host}:{Port}";
}
