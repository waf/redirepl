using Redirepl.Cli;
using Redirepl.Modes;
using Redirepl.Rendering;
using Redirepl.Repl;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// <c>-c</c>: following <c>MOVED</c> and <c>ASK</c> redirects (DESIGN.md §6).
/// </summary>
/// <remarks>
/// The integration server is standalone with cluster support disabled, so these run against
/// <see cref="StubRespServer"/> nodes that send the redirects a cluster would. That is enough,
/// because what is being tested is entirely client-side: the parse, the reconnect, the ASKING
/// handshake, and the fact that a redirect never reaches the renderer as an error.
/// </remarks>
public sealed class ClusterRedirectTests
{
    [Theory]
    [InlineData("MOVED 3999 127.0.0.1:6381", false, 3999, "127.0.0.1", 6381)]
    [InlineData("ASK 3999 127.0.0.1:6381", true, 3999, "127.0.0.1", 6381)]
    [InlineData("MOVED 0 redis-node-2.internal:7000", false, 0, "redis-node-2.internal", 7000)]
    // Unbracketed IPv6: the host is everything up to the last colon, as redis-cli splits it.
    [InlineData("MOVED 16383 ::1:6379", false, 16383, "::1", 6379)]
    public void A_redirect_error_is_parsed_into_a_slot_and_an_endpoint(
        string error, bool ask, int slot, string host, int port)
    {
        Assert.True(ClusterRedirect.TryParse(error, out Redirect redirect));
        Assert.Equal(new Redirect(ask, slot, host, port), redirect);
    }

    [Theory]
    [InlineData("ERR unknown command 'FOO'")]
    [InlineData("WRONGTYPE Operation against a key holding the wrong kind of value")]
    [InlineData("MOVED")]
    [InlineData("MOVED notaslot 127.0.0.1:6379")]
    [InlineData("MOVED 100 127.0.0.1")]
    // "MOVEDX" must not match: the space is part of the prefix.
    [InlineData("MOVEDX 100 127.0.0.1:6379")]
    public void Anything_else_is_left_alone(string error)
    {
        Assert.False(ClusterRedirect.TryParse(error, out _));
    }

    [Fact]
    public async Task Moved_is_followed_to_the_node_that_owns_the_slot()
    {
        await using StubRespServer target = StubRespServer.Start(_ => "$5\r\nvalue\r\n");
        await using StubRespServer origin = StubRespServer.Start(
            _ => $"-MOVED 1234 127.0.0.1:{target.Port}\r\n");

        RedireplResult result = await RedireplProcess.RunAsync(Args(origin, "-c", "GET", "foo"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("value\n", result.Stdout);

        // The redirect itself is never rendered, and the command really is re-sent to the target.
        Assert.DoesNotContain("MOVED", result.Stdout);
        Assert.Equal([["GET", "foo"]], origin.Received);
        Assert.Equal([["GET", "foo"]], target.Received);
    }

    [Fact]
    public async Task Ask_sends_ASKING_before_retrying()
    {
        await using StubRespServer target = StubRespServer.Start(
            command => command[0] == "ASKING" ? "+OK\r\n" : "$5\r\nvalue\r\n");
        await using StubRespServer origin = StubRespServer.Start(
            _ => $"-ASK 1234 127.0.0.1:{target.Port}\r\n");

        RedireplResult result = await RedireplProcess.RunAsync(Args(origin, "-c", "GET", "foo"));

        Assert.Equal("value\n", result.Stdout);

        // ASKING first, then the command — that ordering is the whole point of an ASK redirect.
        Assert.Equal(["ASKING", "GET"], target.ReceivedNames);
    }

    [Fact]
    public async Task Without_dash_c_a_redirect_is_just_an_error_reply()
    {
        await using StubRespServer origin = StubRespServer.Start(_ => "-MOVED 1234 127.0.0.1:6381\r\n");

        RedireplResult result = await RedireplProcess.RunAsync(Args(origin, "GET", "foo"));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("MOVED 1234 127.0.0.1:6381\n\n", result.Stdout);
    }

    [Fact]
    public async Task An_ordinary_error_still_reaches_the_renderer_under_dash_c()
    {
        // The capture-then-replay path exists so a redirect can be intercepted; a normal error has
        // to come out the other side unchanged, including under -e.
        await using StubRespServer origin = StubRespServer.Start(_ => "-WRONGTYPE nope\r\n");

        RedireplResult plain = await RedireplProcess.RunAsync(Args(origin, "-c", "GET", "foo"));
        Assert.Equal(0, plain.ExitCode);
        Assert.Equal("WRONGTYPE nope\n\n", plain.Stdout);

        RedireplResult exitOnError = await RedireplProcess.RunAsync(Args(origin, "-c", "-e", "GET", "foo"));
        Assert.Equal(1, exitOnError.ExitCode);
        Assert.Empty(exitOnError.Stdout);
        Assert.Contains("WRONGTYPE nope", exitOnError.Stderr);
    }

    [Fact]
    public async Task A_redirect_loop_is_abandoned_rather_than_followed_forever()
    {
        // Two nodes that disagree about a slot would otherwise ping-pong the client indefinitely.
        StubRespServer? second = null;
        await using StubRespServer first = StubRespServer.Start(_ => $"-MOVED 1 127.0.0.1:{second!.Port}\r\n");
        second = StubRespServer.Start(_ => $"-MOVED 1 127.0.0.1:{first.Port}\r\n");

        await using (second)
        {
            RedireplResult result = await RedireplProcess.RunAsync(Args(first, "-c", "GET", "foo"));

            Assert.Equal(3, result.ExitCode);
            Assert.Contains($"Gave up after {ClusterRedirect.MaxHops} cluster redirects", result.Stderr);
            Assert.Empty(result.Stdout);
        }
    }

    [Fact]
    public async Task At_the_prompt_a_redirect_is_announced_and_moves_the_session()
    {
        await using StubRespServer target = StubRespServer.Start(_ => "$5\r\nvalue\r\n");
        await using StubRespServer origin = StubRespServer.Start(
            _ => $"-MOVED 1234 127.0.0.1:{target.Port}\r\n");

        var buffer = new SharedBuffer();
        var sink = new OutputSink(buffer);
        RedireplOptions options = Options(origin);
        options.Cluster = true;

        await using var session = new ReplSession(options, sink, colors: false);
        await session.ExecuteLineAsync("GET foo", CancellationToken.None);
        sink.Flush();

        // redis-cli prints this notice only at the prompt, which is why the one-shot tests above
        // assert stdout holds nothing but the value.
        Assert.Contains($"-> Redirected to slot [1234] located at 127.0.0.1:{target.Port}", buffer.Text);
        Assert.Contains("value", buffer.Text);

        // The session followed the redirect, so the next command goes straight to the new node.
        // Filtered to GETs because the prompt also loads COMMAND DOCS on connect.
        await session.ExecuteLineAsync("GET bar", CancellationToken.None);
        Assert.Equal([["GET", "foo"]], Gets(origin));
        Assert.Equal([["GET", "foo"], ["GET", "bar"]], Gets(target));
    }

    private static string[][] Gets(StubRespServer server) =>
        [.. server.Received.Where(c => c[0] == "GET")];

    private static RedireplOptions Options(StubRespServer server) => new()
    {
        Connection =
        {
            Host = "127.0.0.1",
            Port = server.Port,
            ConnectTimeout = 5,
        },
    };

    private static string[] Args(StubRespServer server, params string[] args) =>
        ["-h", "127.0.0.1", "-p", server.Port.ToString(), .. args];
}
