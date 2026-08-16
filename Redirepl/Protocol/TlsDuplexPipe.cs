using System.IO.Pipelines;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Redirepl.Protocol;

/// <summary>
/// The TLS transport: socket → <see cref="NetworkStream"/> → <see cref="SslStream"/> → pipes
/// (DESIGN.md §4.1).
/// </summary>
/// <remarks>
/// <para>
/// This is the one place a <see cref="Stream"/> appears below the protocol layer, and it is
/// unavoidable: .NET has no pipe-native TLS, so even Kestrel sandwiches <see cref="SslStream"/>
/// between pipes. Writing a bespoke pipe-to-stream adapter underneath it would buy nothing over
/// <see cref="NetworkStream"/>, which is why the plaintext path
/// (<see cref="SocketDuplexPipe"/>) keeps its own pump loops rather than sharing this one.
/// </para>
/// <para>
/// Both wrappers are created with <c>leaveOpen: true</c> so the stream's lifetime stays owned here
/// rather than being ended by whichever pipe end completes first.
/// </para>
/// </remarks>
public sealed class TlsDuplexPipe : IRedireplTransport
{
    private readonly SslStream _ssl;
    private readonly NetworkStream _network;
    private int _disposed;

    private TlsDuplexPipe(SslStream ssl, NetworkStream network)
    {
        _ssl = ssl;
        _network = network;
        Input = PipeReader.Create(ssl, new StreamPipeReaderOptions(leaveOpen: true));
        Output = PipeWriter.Create(ssl, new StreamPipeWriterOptions(leaveOpen: true));
    }

    public PipeReader Input { get; }

    public PipeWriter Output { get; }

    public static async Task<TlsDuplexPipe> CreateAsync(
        Socket socket,
        ConnectionOptions options,
        CancellationToken cancellationToken)
    {
        var network = new NetworkStream(socket, ownsSocket: true);
        var ssl = new SslStream(network, leaveInnerStreamOpen: true);

        try
        {
            await ssl
                .AuthenticateAsClientAsync(BuildAuthenticationOptions(options), cancellationToken)
                .ConfigureAwait(false);

            return new TlsDuplexPipe(ssl, network);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or SocketException)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            await network.DisposeAsync().ConfigureAwait(false);

            throw new RedireplConnectionException(
                $"TLS handshake with {options.Describe()} failed: {ex.GetBaseException().Message}",
                ex);
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            await network.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static SslClientAuthenticationOptions BuildAuthenticationOptions(ConnectionOptions options)
    {
        var authentication = new SslClientAuthenticationOptions
        {
            // --sni overrides the name the certificate is checked against, for the usual case of
            // connecting to an IP that a certificate cannot name.
            TargetHost = options.Sni ?? options.Host,
        };

        if (options.ClientCertificateFile is { } certificateFile)
        {
            try
            {
                authentication.ClientCertificates = [LoadClientCertificate(certificateFile, options.ClientKeyFile)];
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or ArgumentException)
            {
                // Pointing --cert at the wrong file is an easy mistake, and the framework's message
                // for it names neither the flag nor the path.
                throw new RedireplConnectionException(
                    $"Could not load the client certificate from {certificateFile}" +
                    (options.ClientKeyFile is { } key ? $" with the key from {key}" : "") +
                    $": {ex.Message.TrimEnd('.', ' ')}. " +
                    "Both must be PEM, and --key is required when the key is in a separate file.",
                    ex);
            }
        }

        X509Certificate2Collection? trusted = LoadTrustRoots(options);
        if (options.InsecureTls)
        {
            authentication.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        }
        else if (trusted is not null)
        {
            authentication.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                ValidateAgainst(trusted, certificate, chain, errors);
        }

        ApplyCipherPolicy(options, authentication);
        return authentication;
    }

    /// <summary>Loads the <c>--cert</c>/<c>--key</c> pair for mutual TLS.</summary>
    /// <remarks>
    /// The PKCS#12 round trip is not ceremony. <see cref="X509Certificate2.CreateFromPemFile"/>
    /// produces a certificate whose private key is an ephemeral in-memory handle, and Windows'
    /// SChannel cannot use one: the handshake fails with "the credentials supplied to the package
    /// were not recognized", which says nothing about certificates at all. Exporting and reloading
    /// gives the key a form SChannel accepts. Other platforms do not need it, so they do not pay
    /// for it.
    /// </remarks>
    private static X509Certificate2 LoadClientCertificate(string certificateFile, string? keyFile)
    {
        X509Certificate2 certificate = X509Certificate2.CreateFromPemFile(certificateFile, keyFile ?? certificateFile);

        if (!OperatingSystem.IsWindows())
        {
            return certificate;
        }

        using (certificate)
        {
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
        }
    }

    /// <summary>
    /// Validates against the roots named by <c>--cacert</c>/<c>--cacertdir</c> instead of the
    /// machine store, which is what makes a private CA usable without installing it.
    /// </summary>
    private static bool ValidateAgainst(
        X509Certificate2Collection trusted,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors)
    {
        if (certificate is null || chain is null)
        {
            return false;
        }

        // A name mismatch is not something a custom root can excuse, so only chain errors are
        // re-checked here.
        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
        {
            return false;
        }

        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Clear();
        chain.ChainPolicy.CustomTrustStore.AddRange(trusted);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;

        return chain.Build(X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert)));
    }

    private static X509Certificate2Collection? LoadTrustRoots(ConnectionOptions options)
    {
        if (options.CaCertificateFile is null && options.CaCertificateDirectory is null)
        {
            return null;
        }

        var roots = new X509Certificate2Collection();

        if (options.CaCertificateFile is { } file)
        {
            roots.ImportFromPemFile(file);
        }

        if (options.CaCertificateDirectory is { } directory)
        {
            foreach (string path in Directory.EnumerateFiles(directory))
            {
                try
                {
                    roots.ImportFromPemFile(path);
                }
                catch (Exception ex) when (ex is CryptographicException or IOException)
                {
                    // --cacertdir names a directory of roots, and a directory routinely holds other
                    // things too (hash symlinks, READMEs). Skipping them matches OpenSSL.
                }
            }
        }

        if (roots.Count == 0)
        {
            throw new RedireplConnectionException(
                $"No certificates were loaded from {options.CaCertificateFile ?? options.CaCertificateDirectory}.",
                null);
        }

        return roots;
    }

    private static void ApplyCipherPolicy(ConnectionOptions options, SslClientAuthenticationOptions authentication)
    {
        if (options.TlsCiphers is null && options.TlsCipherSuites is null)
        {
            return;
        }

        // CipherSuitesPolicy is Linux/macOS only; Windows exposes no equivalent knob. The flags are
        // still accepted so the same command line works everywhere, with a warning rather than a
        // failure (DESIGN.md §4.1).
        if (OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine(
                "Warning: --tls-ciphers and --tls-ciphersuites are not supported on Windows and were ignored.");
            return;
        }

        TlsCipherSuite[] suites =
        [
            .. ParseSuites(options.TlsCiphers),
            .. ParseSuites(options.TlsCipherSuites),
        ];

        if (suites.Length > 0)
        {
            authentication.CipherSuitesPolicy = new CipherSuitesPolicy(suites);
        }
    }

    private static IEnumerable<TlsCipherSuite> ParseSuites(string? list)
    {
        foreach (string name in (list ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Enum.TryParse(name.Replace('-', '_'), ignoreCase: true, out TlsCipherSuite suite))
            {
                yield return suite;
            }
            else
            {
                Console.Error.WriteLine($"Warning: unknown TLS cipher suite '{name}' was ignored.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Input.CompleteAsync().ConfigureAwait(false);
        await Output.CompleteAsync().ConfigureAwait(false);
        await _ssl.DisposeAsync().ConfigureAwait(false);
        await _network.DisposeAsync().ConfigureAwait(false);
    }
}
