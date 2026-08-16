using Redirepl.Protocol;
using Redirepl.Rendering;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// Round-trips every RESP3 type using the server's own canonical encoder via
/// <c>DEBUG PROTOCOL &lt;type&gt;</c> (DESIGN.md §12).
/// </summary>
/// <remarks>
/// <para>
/// This is a stronger check than hand-written wire bytes: it validates the parser against Redis's
/// encoder rather than against our reading of the spec. It caught a real bug — a scalar reply
/// following an attribute was rendered without a leading newline, which the hand-written attribute
/// test missed because an <em>aggregate</em> reply happens to flush the pending newline via its
/// first element.
/// </para>
/// <para>
/// <c>DEBUG</c> is a protected command gated by an immutable startup config, so the test container
/// is started with <c>--enable-debug-command yes</c> (see <see cref="RedisAvailability"/>).
/// </para>
/// </remarks>
[Collection(RedisCollection.Name)]
public sealed class DebugProtocolTests(RedisFixture redis)
{
    [RedisTheory]
    [InlineData("string", RespType.BulkString)]
    [InlineData("integer", RespType.Integer)]
    [InlineData("double", RespType.Double)]
    [InlineData("bignum", RespType.BigNumber)]
    [InlineData("null", RespType.Null)]
    [InlineData("array", RespType.Array)]
    [InlineData("set", RespType.Set)]
    [InlineData("map", RespType.Map)]
    [InlineData("verbatim", RespType.VerbatimString)]
    [InlineData("true", RespType.Boolean)]
    [InlineData("false", RespType.Boolean)]
    public async Task Every_type_parses_to_the_expected_wire_type(string name, RespType expected)
    {
        RespValue value = await Protocol(name);

        Assert.Equal(expected, value.Type);
    }

    [RedisFact]
    public async Task Scalars_carry_their_canonical_payloads()
    {
        Assert.Equal("Hello World", (await Protocol("string")).Text);
        Assert.Equal(12345, (await Protocol("integer")).Integer);
        Assert.Equal("3.141", (await Protocol("double")).Text);
        Assert.Equal("1234567999999999999999999999999999999", (await Protocol("bignum")).Text);
        Assert.True((await Protocol("true")).Boolean);
        Assert.False((await Protocol("false")).Boolean);
    }

    [RedisFact]
    public async Task Verbatim_strings_keep_their_encoding_and_embedded_newlines()
    {
        RespValue value = await Protocol("verbatim");

        Assert.Equal("txt", value.VerbatimEncoding);
        Assert.Equal("This is a verbatim\nstring", value.Text);
    }

    [RedisFact]
    public async Task Aggregates_have_the_expected_shape()
    {
        RespValue array = await Protocol("array");
        Assert.Equal([0L, 1L, 2L], array.Items!.Select(i => i.Integer));

        RespValue set = await Protocol("set");
        Assert.Equal([0L, 1L, 2L], set.Items!.Select(i => i.Integer));

        // The map is {0: false, 1: true, 2: false} — three pairs, so six elements.
        RespValue map = await Protocol("map");
        Assert.Equal(6, map.Items!.Length);
        Assert.False(map.Items[1].Boolean);
        Assert.True(map.Items[3].Boolean);
        Assert.False(map.Items[5].Boolean);
    }

    [RedisFact]
    public async Task An_attribute_is_attached_to_the_reply_that_follows_it()
    {
        RespValue value = await Protocol("attrib");

        Assert.Equal(RespType.BulkString, value.Type);
        Assert.Equal("Some real reply following the attribute", value.Text);

        Assert.NotNull(value.Attributes);
        Assert.Equal(RespType.Attribute, value.Attributes!.Type);
        RespValue popularity = value.Attributes["key-popularity"]!;
        Assert.Equal("key:123", popularity.Items![0].Text);
        Assert.Equal(90, popularity.Items[1].Integer);
    }

    [RedisFact]
    public async Task A_push_arriving_after_a_reply_is_routed_out_of_band_on_the_next_command()
    {
        // DEBUG PROTOCOL push sends the reply first and the push frame after it, so the push is
        // still buffered when the next command is issued.
        await using RespConnection connection = await RespConnection.ConnectAsync(
            RedisFixture.CreateOptions(), CancellationToken.None);

        var pushes = new RespValueBuilder();
        connection.PushVisitor = pushes;

        RespValue reply = await connection.ExecuteToValueAsync(
            [CommandArg.Text("DEBUG"), CommandArg.Text("PROTOCOL"), CommandArg.Text("push")],
            CancellationToken.None);
        Assert.Equal("Some real reply following the push reply", reply.Text);

        RespValue pong = await connection.ExecuteToValueAsync([CommandArg.Text("PING")], CancellationToken.None);

        Assert.Equal("PONG", pong.Text);
        Assert.Equal(RespType.Push, pushes.Result.Type);
        Assert.Equal("server-cpu-usage", pushes.Result.Items![0].Text);
        Assert.Equal(42, pushes.Result.Items[1].Integer);
    }

    [RedisTheory]
    [InlineData("string", "\"Hello World\"\n")]
    [InlineData("integer", "(integer) 12345\n")]
    [InlineData("double", "(double) 3.141\n")]
    [InlineData("bignum", "(big number) 1234567999999999999999999999999999999\n")]
    [InlineData("null", "(nil)\n")]
    [InlineData("true", "(true)\n")]
    [InlineData("false", "(false)\n")]
    [InlineData("verbatim", "This is a verbatim\nstring\n")]
    [InlineData("array", "1) (integer) 0\n2) (integer) 1\n3) (integer) 2\n")]
    [InlineData("set", "1~ (integer) 0\n2~ (integer) 1\n3~ (integer) 2\n")]
    [InlineData("map", "1# (integer) 0 => (false)\n2# (integer) 1 => (true)\n3# (integer) 2 => (false)\n")]
    [InlineData("attrib",
        "(attribute) 1# \"key-popularity\" => \n" +
        "   1) \"key:123\"\n" +
        "   2) (integer) 90\n" +
        "\"Some real reply following the attribute\"\n")]
    public async Task Human_format_of_every_canonical_type(string name, string expected)
    {
        RedireplResult result = await RedireplProcess.RunAsync(
        [
            "-h", RedisAvailability.Host,
            "-p", RedisAvailability.Port.ToString(),
            "--no-raw", "DEBUG", "PROTOCOL", name,
        ]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.Stdout);
    }

    private async Task<RespValue> Protocol(string name) =>
        await redis.ExecuteAsync("DEBUG", "PROTOCOL", name);
}
