using System.Text;
using Redirepl.Protocol;
using Redirepl.Rendering;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// Exact-byte tests for the output formats (DESIGN.md §7).
/// </summary>
/// <remarks>
/// The expectations for common replies were captured from redis-cli 8.10.0 and are also checked
/// live against it by <see cref="ParityTests"/>. The cases here additionally cover the three frame
/// types redis-cli's hiredis rejects with a protocol error — big numbers, blob errors and
/// attributes — where redirepl defines the format itself.
/// </remarks>
public sealed class RendererTests
{
    [Theory]
    // Scalars.
    [InlineData("+OK\r\n", "OK\n")]
    [InlineData("-ERR bad\r\n", "(error) ERR bad\n")]
    [InlineData("!9\r\nBAD thing\r\n", "(error) BAD thing\n")]
    [InlineData(":42\r\n", "(integer) 42\n")]
    [InlineData(",3.14\r\n", "(double) 3.14\n")]
    [InlineData(",inf\r\n", "(double) inf\n")]
    [InlineData("_\r\n", "(nil)\n")]
    [InlineData("#t\r\n", "(true)\n")]
    [InlineData("#f\r\n", "(false)\n")]
    [InlineData("(3492890328409238509324850943850943825024385\r\n",
        "(big number) 3492890328409238509324850943850943825024385\n")]
    [InlineData("=15\r\ntxt:Some string\r\n", "Some string\n")]
    [InlineData("$5\r\nhello\r\n", "\"hello\"\n")]
    // Aggregates.
    [InlineData("*0\r\n", "(empty array)\n")]
    [InlineData("%0\r\n", "(empty hash)\n")]
    [InlineData("~0\r\n", "(empty set)\n")]
    [InlineData("*2\r\n$3\r\none\r\n$3\r\ntwo\r\n", "1) \"one\"\n2) \"two\"\n")]
    [InlineData("~2\r\n$1\r\na\r\n$1\r\nb\r\n", "1~ \"a\"\n2~ \"b\"\n")]
    [InlineData("%2\r\n$2\r\nf1\r\n$2\r\nv1\r\n$2\r\nf2\r\n$2\r\nv2\r\n", "1# \"f1\" => \"v1\"\n2# \"f2\" => \"v2\"\n")]
    // Nested aggregates continue on the line of their own index.
    [InlineData("*3\r\n:1\r\n*2\r\n:2\r\n:3\r\n$1\r\nx\r\n",
        "1) (integer) 1\n2) 1) (integer) 2\n   2) (integer) 3\n3) \"x\"\n")]
    public async Task Human_format(string wire, string expected)
    {
        string actual = await RenderTty(wire);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Human_format_pads_the_index_column_to_the_widest_index()
    {
        var wire = new StringBuilder("*12\r\n");
        for (int i = 1; i <= 12; i++)
        {
            wire.Append($":{i * 100}\r\n");
        }

        string actual = await RenderTty(wire.ToString());

        Assert.StartsWith(" 1) (integer) 100\n", actual);
        Assert.Contains("\n 9) (integer) 900\n", actual);
        Assert.Contains("\n10) (integer) 1000\n", actual);
        Assert.EndsWith("\n12) (integer) 1200\n", actual);
    }

    [Theory]
    // A single-line map value stays on the "=> " line.
    [InlineData("%1\r\n$1\r\nk\r\n*1\r\n:1\r\n", "1# \"k\" => 1) (integer) 1\n")]
    [InlineData("%1\r\n$1\r\nk\r\n*0\r\n", "1# \"k\" => (empty array)\n")]
    [InlineData("%1\r\n$1\r\nk\r\n%1\r\n$1\r\nn\r\n$1\r\nv\r\n", "1# \"k\" => 1# \"n\" => \"v\"\n")]
    // A multi-line one moves to its own line, indented.
    [InlineData("%1\r\n$1\r\nk\r\n*2\r\n:1\r\n:2\r\n",
        "1# \"k\" => \n   1) (integer) 1\n   2) (integer) 2\n")]
    // The indent belongs to the outermost aggregate that was deferred through.
    [InlineData("%1\r\n$1\r\nk\r\n*1\r\n*2\r\n:1\r\n:2\r\n",
        "1# \"k\" => \n   1) 1) (integer) 1\n      2) (integer) 2\n")]
    public async Task Human_format_places_multi_line_map_values_on_their_own_line(string wire, string expected)
    {
        string actual = await RenderTty(wire);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Human_format_escapes_non_printable_bytes_like_sdscatrepr()
    {
        string actual = await RenderTty("$5\r\na\tb\0z\r\n");

        Assert.Equal("\"a\\tb\\x00z\"\n", actual);
    }

    [Fact]
    public async Task Human_format_renders_attributes_before_the_reply_they_decorate()
    {
        const string wire =
            "|1\r\n$14\r\nkey-popularity\r\n" +
            "%2\r\n$7\r\nkey:123\r\n,90\r\n$7\r\nkey:456\r\n,45\r\n" +
            "*2\r\n:2039123\r\n:9543892\r\n";

        string actual = await RenderTty(wire);

        // Note the trailing space after "=>": the map value moved to its own line, exactly as it
        // does for an ordinary multi-line map value.
        Assert.Equal(
            "(attribute) 1# \"key-popularity\" => \n" +
            "   1# \"key:123\" => (double) 90\n" +
            "   2# \"key:456\" => (double) 45\n" +
            "1) (integer) 2039123\n" +
            "2) (integer) 9543892\n",
            actual);
    }

    [Fact]
    public async Task A_scalar_reply_after_an_attribute_starts_on_its_own_line()
    {
        // Regression: at the top level there is no index to write, so BeginElement used to return
        // without flushing the newline left pending by the attribute, and the reply was appended to
        // the attribute's last line. An aggregate reply hid the bug because its first element
        // flushes. These are the exact bytes `DEBUG PROTOCOL attrib` sends.
        const string wire =
            "|1\r\n$14\r\nkey-popularity\r\n*2\r\n$7\r\nkey:123\r\n:90\r\n" +
            "$39\r\nSome real reply following the attribute\r\n";

        string actual = await RenderTty(wire);

        Assert.Equal(
            "(attribute) 1# \"key-popularity\" => \n" +
            "   1) \"key:123\"\n" +
            "   2) (integer) 90\n" +
            "\"Some real reply following the attribute\"\n",
            actual);
    }

    [Fact]
    public async Task Human_format_shares_an_index_between_a_nested_attribute_and_the_value_it_decorates()
    {
        // The RESP3 spec's example. There is no redis-cli precedent — it aborts on attributes —
        // so redirepl defines this: the attribute does not consume an index, it borrows the one
        // belonging to the element it describes.
        string actual = await RenderTty("*3\r\n:1\r\n:2\r\n|1\r\n+ttl\r\n:3600\r\n:3\r\n");

        Assert.Equal(
            "1) (integer) 1\n" +
            "2) (integer) 2\n" +
            "3) (attribute) 1# ttl => (integer) 3600\n" +
            "3) (integer) 3\n",
            actual);
    }

    [Fact]
    public async Task Raw_format_drops_attributes_so_the_payload_stays_exact()
    {
        // -o and shell redirection must yield the value's bytes and nothing else, so out-of-band
        // metadata is not mixed into them.
        byte[] rendered = await RespTestHarness.RenderAsync(
            RespTestHarness.Wire("|1\r\n+ttl\r\n:60\r\n$5\r\nhello\r\n"),
            sink => new RawRenderer(sink, "\n"u8.ToArray(), []));

        Assert.Equal("hello", RespTestHarness.Text(rendered));
    }

    [Fact]
    public async Task Pushes_are_marked_and_stay_aligned_under_the_marker()
    {
        const string wire = ">3\r\n$7\r\nmessage\r\n$8\r\nsomechan\r\n$10\r\nthis is ok\r\n";

        byte[] rendered = await RespTestHarness.RenderAsync(
            RespTestHarness.Wire(wire),
            sink => new PushPrefixVisitor(new TtyRenderer(sink, colors: false), sink));

        Assert.Equal(
            "(push) 1) \"message\"\n       2) \"somechan\"\n       3) \"this is ok\"\n",
            RespTestHarness.Text(rendered));
    }

    [Theory]
    [InlineData("+OK\r\n", "OK\n")]
    [InlineData(":42\r\n", "42\n")]
    [InlineData("_\r\n", "\n")]
    [InlineData(",1.5\r\n", "1.5\n")]
    [InlineData("#t\r\n", "(true)\n")]
    [InlineData("$5\r\nhello\r\n", "hello\n")]
    [InlineData("=15\r\ntxt:Some string\r\n", "Some string\n")]
    [InlineData("-ERR bad\r\n", "ERR bad\n\n")]
    [InlineData("*0\r\n", "\n")]
    [InlineData("*2\r\n$3\r\none\r\n$3\r\ntwo\r\n", "one\ntwo\n")]
    [InlineData("%2\r\n$2\r\nf1\r\n$2\r\nv1\r\n$2\r\nf2\r\n$2\r\nv2\r\n", "f1 v1\nf2 v2\n")]
    public async Task Raw_format(string wire, string expected)
    {
        byte[] rendered = await RespTestHarness.RenderAsync(
            RespTestHarness.Wire(wire),
            sink => new RawRenderer(sink, "\n"u8.ToArray(), "\n"u8.ToArray()));

        Assert.Equal(expected, RespTestHarness.Text(rendered));
    }

    [Fact]
    public async Task Raw_format_honours_custom_delimiters()
    {
        byte[] rendered = await RespTestHarness.RenderAsync(
            RespTestHarness.Wire("*2\r\n$3\r\none\r\n$3\r\ntwo\r\n"),
            sink => new RawRenderer(sink, "|"u8.ToArray(), "#"u8.ToArray()));

        Assert.Equal("one|two#", RespTestHarness.Text(rendered));
    }

    [Fact]
    public async Task Raw_format_is_binary_exact_for_a_streamed_body()
    {
        byte[] payload = new byte[8192];
        Random.Shared.NextBytes(payload);
        byte[] wire = [.. Encoding.ASCII.GetBytes($"${payload.Length}\r\n"), .. payload, .. "\r\n"u8];

        byte[] rendered = await RespTestHarness.RenderAsync(
            wire,
            sink => new RawRenderer(sink, "\n"u8.ToArray(), []),
            streamThreshold: 128);

        Assert.Equal(payload, rendered);
    }

    [Fact]
    public async Task Human_format_escapes_a_streamed_body_the_same_as_a_buffered_one()
    {
        byte[] payload = new byte[4096];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)i;
        }

        byte[] wire = [.. Encoding.ASCII.GetBytes($"${payload.Length}\r\n"), .. payload, .. "\r\n"u8];

        byte[] streamed = await RespTestHarness.RenderAsync(
            wire, sink => new TtyRenderer(sink, colors: false), streamThreshold: 100);
        byte[] buffered = await RespTestHarness.RenderAsync(
            wire, sink => new TtyRenderer(sink, colors: false), streamThreshold: long.MaxValue);

        Assert.Equal(RespTestHarness.Text(buffered), RespTestHarness.Text(streamed));
    }

    private static async Task<string> RenderTty(string wire)
    {
        byte[] rendered = await RespTestHarness.RenderAsync(
            RespTestHarness.Wire(wire),
            sink => new TtyRenderer(sink, colors: false));

        return RespTestHarness.Text(rendered);
    }
}
