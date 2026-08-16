using Redirepl.Cli;
using Redirepl.Protocol;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// The TLS transport (DESIGN.md §4.1), against a real <c>SslStream</c> handshake.
/// </summary>
/// <remarks>
/// The integration server is plaintext-only, so these run against
/// <see cref="TlsRespServer"/> — a stub that speaks just enough RESP3 to complete the handshake and
/// answer a command. That is enough to cover what is actually redirepl-specific here: certificate
/// validation policy, and the fact that the protocol layer above the transport cannot tell TLS from
/// plaintext.
/// </remarks>
public sealed class TlsTests
{
    [Fact]
    public async Task A_command_round_trips_over_tls()
    {
        await using TlsRespServer server = TlsRespServer.Start();

        await using RespConnection connection = await RespConnection.ConnectAsync(
            Options(server, o => o.CaCertificateFile = WriteCertificate(server)), CancellationToken.None);

        Assert.Equal("redis", connection.ServerName);
        Assert.Equal("8.10.0", connection.ServerVersion);

        RespValue reply = await connection.ExecuteToValueAsync([CommandArg.Text("PING")], CancellationToken.None);
        Assert.Equal("PONG", reply.Text);
    }

    [Fact]
    public async Task An_untrusted_certificate_is_refused()
    {
        await using TlsRespServer server = TlsRespServer.Start();

        // No --cacert and no --insecure: the self-signed certificate is not in any machine store.
        RedireplConnectionException failure = await Assert.ThrowsAsync<RedireplConnectionException>(
            () => RespConnection.ConnectAsync(Options(server), CancellationToken.None));

        Assert.Contains("TLS handshake", failure.Message);
    }

    [Fact]
    public async Task Insecure_accepts_a_certificate_that_would_otherwise_be_refused()
    {
        await using TlsRespServer server = TlsRespServer.Start();

        await using RespConnection connection = await RespConnection.ConnectAsync(
            Options(server, o => o.InsecureTls = true), CancellationToken.None);

        RespValue reply = await connection.ExecuteToValueAsync([CommandArg.Text("PING")], CancellationToken.None);
        Assert.Equal("PONG", reply.Text);
    }

    [Fact]
    public async Task A_cacert_directory_is_searched_for_roots()
    {
        await using TlsRespServer server = TlsRespServer.Start();
        server.WriteCertificateFile();

        // A directory of roots routinely holds other files; they must be skipped, not fatal.
        File.WriteAllText(Path.Combine(server.ScratchDirectory, "README.txt"), "not a certificate");

        await using RespConnection connection = await RespConnection.ConnectAsync(
            Options(server, o => o.CaCertificateDirectory = server.ScratchDirectory), CancellationToken.None);

        RespValue reply = await connection.ExecuteToValueAsync([CommandArg.Text("PING")], CancellationToken.None);
        Assert.Equal("PONG", reply.Text);
    }

    [Fact]
    public async Task A_trusted_root_still_does_not_excuse_a_name_mismatch()
    {
        await using TlsRespServer server = TlsRespServer.Start();

        // The certificate names localhost and 127.0.0.1, so --sni for anything else must fail even
        // though the root itself is trusted: --cacert answers "who signed this", not "who is this".
        RedireplConnectionException failure = await Assert.ThrowsAsync<RedireplConnectionException>(
            () => RespConnection.ConnectAsync(
                Options(server, o =>
                {
                    o.CaCertificateFile = WriteCertificate(server);
                    o.Sni = "wrong.example.com";
                }),
                CancellationToken.None));

        Assert.Contains("TLS handshake", failure.Message);
    }

    [Fact]
    public async Task Sni_selects_the_name_the_certificate_is_checked_against()
    {
        await using TlsRespServer server = TlsRespServer.Start();

        // Connecting to an IP but validating against the DNS name is the usual reason --sni exists.
        await using RespConnection connection = await RespConnection.ConnectAsync(
            Options(server, o =>
            {
                o.CaCertificateFile = WriteCertificate(server);
                o.Sni = "localhost";
            }),
            CancellationToken.None);

        RespValue reply = await connection.ExecuteToValueAsync([CommandArg.Text("PING")], CancellationToken.None);
        Assert.Equal("PONG", reply.Text);
    }

    [Fact]
    public async Task A_large_value_streams_over_tls_like_any_other_transport()
    {
        await using TlsRespServer server = TlsRespServer.Start();
        string payload = new('x', 200_000);

        await using RespConnection connection = await RespConnection.ConnectAsync(
            Options(server, o =>
            {
                o.InsecureTls = true;

                // Below the payload size, so the reply is delivered as a streamed body rather than
                // a buffered scalar — the path that has to work identically over SslStream.
                o.StreamThreshold = 1024;
            }),
            CancellationToken.None);

        RespValue reply = await connection.ExecuteToValueAsync(
            [CommandArg.Text("ECHO"), CommandArg.Text(payload)], CancellationToken.None);

        Assert.Equal(payload.Length, reply.Bytes.Length);
    }

    [Fact]
    public async Task A_client_certificate_is_offered_for_mutual_tls()
    {
        await using TlsRespServer server = TlsRespServer.Start(requireClientCertificate: true);

        // The stub accepts any client certificate, so reusing the server's own key pair is enough
        // to prove redirepl loaded one from --cert/--key and offered it.
        (string certificate, string key) = server.WriteKeyPair();

        await using RespConnection connection = await RespConnection.ConnectAsync(
            Options(server, o =>
            {
                o.InsecureTls = true;
                o.ClientCertificateFile = certificate;
                o.ClientKeyFile = key;
            }),
            CancellationToken.None);

        RespValue reply = await connection.ExecuteToValueAsync([CommandArg.Text("PING")], CancellationToken.None);

        Assert.Equal("PONG", reply.Text);
        Assert.Contains("CN=redirepl-test", server.ClientCertificateSubjects);
    }

    [Fact]
    public async Task A_client_certificate_that_cannot_be_loaded_names_the_file_and_the_flag()
    {
        await using TlsRespServer server = TlsRespServer.Start();

        // A certificate with no key alongside it: the framework's own message for this names
        // neither the path nor which flag was wrong.
        string certificate = server.WriteCertificateFile();

        RedireplConnectionException failure = await Assert.ThrowsAsync<RedireplConnectionException>(
            () => RespConnection.ConnectAsync(
                Options(server, o =>
                {
                    o.InsecureTls = true;
                    o.ClientCertificateFile = certificate;
                }),
                CancellationToken.None));

        Assert.Contains(certificate, failure.Message);
        Assert.Contains("--key is required", failure.Message);
    }

    [Fact]
    public async Task The_binary_connects_over_tls_from_the_command_line()
    {
        await using TlsRespServer server = TlsRespServer.Start();

        // --cacert alone implies --tls, and --sni picks the name to validate against while
        // connecting by address.
        RedireplResult result = await RedireplProcess.RunAsync(
        [
            "-h", "127.0.0.1", "-p", server.Port.ToString(),
            "--cacert", server.WriteCertificateFile(), "--sni", "localhost",
            "PING",
        ]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("PONG\n", result.Stdout);
        Assert.Empty(result.Stderr);
    }

    [Fact]
    public async Task The_binary_reports_a_refused_certificate_and_exits_three()
    {
        await using TlsRespServer server = TlsRespServer.Start();

        RedireplResult result = await RedireplProcess.RunAsync(["-h", "127.0.0.1", "-p", server.Port.ToString(), "--tls", "PING"]);

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("TLS handshake", result.Stderr);
        Assert.Empty(result.Stdout);
    }

    [Fact]
    public void A_rediss_uri_implies_tls()
    {
        Assert.True(Bind(["-u", "rediss://localhost:6380/2", "PING"]).Connection.UseTls);
        Assert.False(Bind(["-u", "redis://localhost:6380/2", "PING"]).Connection.UseTls);
    }

    [Theory]
    [InlineData("--sni", "example.com")]
    [InlineData("--insecure", null)]
    [InlineData("--tls-ciphersuites", "TLS_AES_128_GCM_SHA256")]
    public void Any_tls_flag_implies_tls(string flag, string? value)
    {
        string[] args = value is null ? [flag, "PING"] : [flag, value, "PING"];

        Assert.True(Bind(args).Connection.UseTls);
        Assert.False(Bind(["PING"]).Connection.UseTls);
    }

    [Fact]
    public void Tls_files_are_checked_before_a_connection_is_attempted()
    {
        var parser = new RedireplCommandLine();

        Assert.False(parser.TryBind(parser.Parse(["--cacert", "no-such-file.pem", "PING"]), out _, out string missing));
        Assert.Contains("--cacert file not found", missing);

        Assert.False(parser.TryBind(parser.Parse(["--key", "k.pem", "PING"]), out _, out string orphan));
        Assert.Contains("--key needs --cert", orphan);
    }

    private static RedireplOptions Bind(string[] args)
    {
        var parser = new RedireplCommandLine();
        Assert.True(parser.TryBind(parser.Parse(args), out RedireplOptions options, out string error), error);
        return options;
    }

    private static string WriteCertificate(TlsRespServer server) => server.WriteCertificateFile();

    private static ConnectionOptions Options(TlsRespServer server, Action<ConnectionOptions>? configure = null)
    {
        var options = new ConnectionOptions
        {
            Host = "127.0.0.1",
            Port = server.Port,
            UseTls = true,
            ConnectTimeout = 10,
        };

        configure?.Invoke(options);
        return options;
    }
}
