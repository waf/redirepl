using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Redirepl.Tests.Infrastructure;

/// <summary>
/// A minimal RESP3 server behind TLS, with a certificate generated for the test run.
/// </summary>
/// <remarks>
/// The integration server is plaintext-only, so this is what exercises
/// <see cref="Redirepl.Protocol.TlsDuplexPipe"/> end to end: a real handshake, a real
/// <c>SslStream</c>, and enough of the protocol to answer <c>HELLO 3</c> and a command. It speaks
/// only what these tests need — it is a fixture, not a Redis implementation.
/// </remarks>
public sealed class TlsRespServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate;
    private readonly string _privateKeyPem;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _accepting;

    private TlsRespServer(
        TcpListener listener,
        X509Certificate2 certificate,
        string privateKeyPem,
        bool requireClientCertificate)
    {
        _listener = listener;
        _certificate = certificate;
        _privateKeyPem = privateKeyPem;
        _accepting = AcceptLoopAsync(requireClientCertificate);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>The server certificate, PEM-encoded, for passing to <c>--cacert</c>.</summary>
    public string CertificatePem => _certificate.ExportCertificatePem();

    /// <summary>Client certificates seen during the handshake, for mutual-TLS assertions.</summary>
    public List<string> ClientCertificateSubjects { get; } = [];

    public static TlsRespServer Start(bool requireClientCertificate = false)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        (X509Certificate2 certificate, string privateKeyPem) = CreateCertificate();
        return new TlsRespServer(listener, certificate, privateKeyPem, requireClientCertificate);
    }

    /// <summary>
    /// A scratch directory for this server's PEM files, removed when the server is disposed.
    /// </summary>
    public string ScratchDirectory { get; } = Directory.CreateTempSubdirectory("redirepl-tls").FullName;

    /// <summary>Writes a PEM file of the server certificate and returns its path.</summary>
    public string WriteCertificateFile(string? path = null)
    {
        path ??= Path.Combine(ScratchDirectory, "server.pem");
        File.WriteAllText(path, CertificatePem);
        return path;
    }

    /// <summary>
    /// Writes a certificate and its private key as separate PEM files, the shape <c>--cert</c> and
    /// <c>--key</c> expect.
    /// </summary>
    public (string Certificate, string Key) WriteKeyPair()
    {
        string certificate = WriteCertificateFile(Path.Combine(ScratchDirectory, "client.pem"));
        string key = Path.Combine(ScratchDirectory, "client.key");

        // Exported from the generating key, not from the certificate: on Windows the key that
        // comes back out of a PKCS#12 round trip is a non-exportable CNG handle.
        File.WriteAllText(key, _privateKeyPem);

        return (certificate, key);
    }

    /// <summary>
    /// A self-signed certificate naming both <c>localhost</c> and 127.0.0.1, so a test can connect
    /// by either and still exercise real name validation.
    /// </summary>
    private static (X509Certificate2 Certificate, string PrivateKeyPem) CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            new X500DistinguishedName("CN=redirepl-test"), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));

        // KeyCertSign is not decoration: this certificate is its own trust root, since the tests
        // hand it to --cacert and then connect to the server presenting it. OpenSSL refuses to
        // treat a CA certificate as an issuer unless its key usage allows certificate signing, so
        // without this the chain build inside TlsDuplexPipe.ValidateAgainst fails and every
        // --cacert test fails on Linux while passing on Windows, whose chain engine does not
        // enforce it (CLAUDE.md, "Windows TLS is not Linux TLS").
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature
                | X509KeyUsageFlags.KeyEncipherment
                | X509KeyUsageFlags.KeyCertSign,
                false));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));

        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());

        X509Certificate2 certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));

        // Round-tripping through PKCS#12 is required on Windows: SslStream cannot use the ephemeral
        // key handle that CreateSelfSigned returns.
        return (X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null),
                key.ExportPkcs8PrivateKeyPem());
    }

    private async Task AcceptLoopAsync(bool requireClientCertificate)
    {
        while (!_shutdown.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = ServeAsync(client, requireClientCertificate);
        }
    }

    private async Task ServeAsync(TcpClient client, bool requireClientCertificate)
    {
        using (client)
        await using (var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false))
        {
            try
            {
                await ssl.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                        ClientCertificateRequired = requireClientCertificate,
                        RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                        {
                            if (certificate is not null)
                            {
                                lock (ClientCertificateSubjects)
                                {
                                    ClientCertificateSubjects.Add(certificate.Subject);
                                }
                            }

                            return true;
                        },
                    },
                    _shutdown.Token);

                await ConverseAsync(ssl);
            }
            catch (Exception)
            {
                // A rejected handshake or an abandoned connection is what several tests assert on.
            }
        }
    }

    /// <summary>Answers commands until the client goes away.</summary>
    private async Task ConverseAsync(SslStream ssl)
    {
        var reader = new StreamReader(ssl, Encoding.UTF8);

        while (await ReadCommandAsync(reader) is { Count: > 0 } command)
        {
            string reply = command[0].ToUpperInvariant() switch
            {
                "HELLO" => "%3\r\n$6\r\nserver\r\n$5\r\nredis\r\n$7\r\nversion\r\n$6\r\n8.10.0\r\n$5\r\nproto\r\n:3\r\n",
                "PING" => "+PONG\r\n",
                "ECHO" => $"${Encoding.UTF8.GetByteCount(command[1])}\r\n{command[1]}\r\n",
                _ => $"-ERR unknown command '{command[0]}'\r\n",
            };

            await ssl.WriteAsync(Encoding.UTF8.GetBytes(reply), _shutdown.Token);
            await ssl.FlushAsync(_shutdown.Token);
        }
    }

    /// <summary>Reads one <c>*N</c> array of bulk strings, the only shape a client ever sends.</summary>
    private static async Task<List<string>?> ReadCommandAsync(StreamReader reader)
    {
        if (await reader.ReadLineAsync() is not { Length: > 1 } header || header[0] != '*' ||
            !int.TryParse(header[1..], out int count))
        {
            return null;
        }

        var args = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            if (await reader.ReadLineAsync() is not { Length: > 1 } || await reader.ReadLineAsync() is not { } value)
            {
                return null;
            }

            args.Add(value);
        }

        return args;
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        _listener.Stop();

        try
        {
            await _accepting;
        }
        catch
        {
            // Teardown races are expected and uninteresting.
        }

        _certificate.Dispose();
        _shutdown.Dispose();

        try
        {
            Directory.Delete(ScratchDirectory, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory is not worth failing a test over.
        }
    }
}
