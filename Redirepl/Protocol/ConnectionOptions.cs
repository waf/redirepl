using System.Net;
using System.Net.Sockets;

namespace Redirepl.Protocol;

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

    /// <summary><c>--sni</c>: the name the server certificate is checked against.</summary>
    public string? Sni { get; set; }

    /// <summary><c>--cacert</c>: a PEM file of roots to trust instead of the machine store.</summary>
    public string? CaCertificateFile { get; set; }

    /// <summary><c>--cacertdir</c>: a directory of PEM roots to trust.</summary>
    public string? CaCertificateDirectory { get; set; }

    /// <summary><c>--insecure</c>: accept any server certificate, valid or not.</summary>
    public bool InsecureTls { get; set; }

    /// <summary><c>--cert</c>: PEM client certificate for mutual TLS.</summary>
    public string? ClientCertificateFile { get; set; }

    /// <summary><c>--key</c>: PEM private key for <see cref="ClientCertificateFile"/>.</summary>
    public string? ClientKeyFile { get; set; }

    /// <summary><c>--tls-ciphers</c>: colon-separated TLS 1.2-and-below cipher list.</summary>
    public string? TlsCiphers { get; set; }

    /// <summary><c>--tls-ciphersuites</c>: colon-separated TLS 1.3 cipher suite list.</summary>
    public string? TlsCipherSuites { get; set; }

    public long StreamThreshold { get; set; } = RespReader.DefaultStreamThreshold;

    public EndPoint CreateEndPoint() => UnixSocket is not null
        ? new UnixDomainSocketEndPoint(UnixSocket)
        : new DnsEndPoint(Host, Port);

    /// <summary>How the server should be named in prompts and diagnostics.</summary>
    public string Describe() => UnixSocket is not null ? UnixSocket : $"{Host}:{Port}";
}
