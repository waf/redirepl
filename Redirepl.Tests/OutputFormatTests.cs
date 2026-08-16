using System.Text;
using System.Text.Json;
using Redirepl.Protocol;
using Redirepl.Rendering;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// Exact-byte tests for <c>--json</c>, <c>--quoted-json</c> and <c>--csv</c> (DESIGN.md §7.3).
/// </summary>
/// <remarks>
/// Every expectation that redis-cli can also produce was captured from redis-cli 8.10.0 and is
/// re-checked live by <see cref="ParityTests"/>. The rest are the cases where redis-cli's JSON
/// output is not valid JSON (errors, non-finite doubles) or where it fails outright (big numbers,
/// attributes); those are redirepl's documented deviations, and
/// <see cref="Json_output_is_always_a_single_valid_document"/> is what holds them together.
/// </remarks>
public sealed class OutputFormatTests
{
    [Theory]
    // Scalars.
    [InlineData("+OK\\r\\n", "\"OK\"\n")]
    [InlineData("$5\\r\\nhello\\r\\n", "\"hello\"\n")]
    [InlineData("=15\\r\\ntxt:Some string\\r\\n", "\"Some string\"\n")]
    [InlineData(":42\\r\\n", "42\n")]
    [InlineData(",3.141\\r\\n", "3.141\n")]
    [InlineData(",2\\r\\n", "2\n")]
    [InlineData("_\\r\\n", "null\n")]
    [InlineData("#t\\r\\n", "true\n")]
    [InlineData("#f\\r\\n", "false\n")]
    // Aggregates.
    [InlineData("*0\\r\\n", "[]\n")]
    [InlineData("~0\\r\\n", "[]\n")]
    [InlineData("%0\\r\\n", "{}\n")]
    [InlineData("*3\\r\\n$1\\r\\na\\r\\n$1\\r\\nb\\r\\n$1\\r\\nc\\r\\n", "[\"a\",\"b\",\"c\"]\n")]
    [InlineData("~2\\r\\n$1\\r\\nx\\r\\n$1\\r\\ny\\r\\n", "[\"x\",\"y\"]\n")]
    [InlineData("%2\\r\\n$2\\r\\nf1\\r\\n$2\\r\\nv1\\r\\n$2\\r\\nf2\\r\\n$2\\r\\nv2\\r\\n",
        "{\"f1\":\"v1\",\"f2\":\"v2\"}\n")]
    [InlineData("*3\\r\\n:1\\r\\n*2\\r\\n:2\\r\\n:3\\r\\n$1\\r\\nx\\r\\n", "[1,[2,3],\"x\"]\n")]
    [InlineData("*3\\r\\n:1\\r\\n*0\\r\\n:2\\r\\n", "[1,[],2]\n")]
    // Non-string map keys are stringified, exactly as redis-cli does.
    [InlineData("%3\\r\\n:0\\r\\n#f\\r\\n:1\\r\\n#t\\r\\n:2\\r\\n#f\\r\\n", "{\"0\":false,\"1\":true,\"2\":false}\n")]
    public async Task Json_format(string wire, string expected)
    {
        Assert.Equal(expected, await RenderJson(wire, quoted: false));
    }

    [Theory]
    // redis-cli writes `error:"…"`, which no JSON parser accepts.
    [InlineData("-ERR bad\\r\\n", "{\"error\":\"ERR bad\"}\n")]
    [InlineData("!9\\r\\nBAD thing\\r\\n", "{\"error\":\"BAD thing\"}\n")]
    // redis-cli writes these bare, producing `inf` / `nan` where a number belongs.
    [InlineData(",inf\\r\\n", "\"inf\"\n")]
    [InlineData(",-inf\\r\\n", "\"-inf\"\n")]
    [InlineData(",nan\\r\\n", "\"nan\"\n")]
    // redis-cli prints "Unknown reply type: 13" and renders nothing.
    [InlineData("(3492890328409238509324850943850943825024385\\r\\n",
        "\"3492890328409238509324850943850943825024385\"\n")]
    public async Task Json_format_keeps_the_document_valid_where_redis_cli_does_not(string wire, string expected)
    {
        Assert.Equal(expected, await RenderJson(wire, quoted: false));
    }

    [Theory]
    // Leading, so the reply it decorates is still the whole document — and no stray comma appears.
    [InlineData("|1\\r\\n$1\\r\\nk\\r\\n:1\\r\\n$5\\r\\nhello\\r\\n", "\"hello\"\n")]
    [InlineData("|1\\r\\n$1\\r\\nk\\r\\n:1\\r\\n*2\\r\\n:1\\r\\n:2\\r\\n", "[1,2]\n")]
    // Nested inside the reply, at the front and in the middle of an array.
    [InlineData("*2\\r\\n|1\\r\\n$1\\r\\nk\\r\\n:1\\r\\n:7\\r\\n:8\\r\\n", "[7,8]\n")]
    [InlineData("*2\\r\\n:7\\r\\n|1\\r\\n$1\\r\\nk\\r\\n:1\\r\\n:8\\r\\n", "[7,8]\n")]
    public async Task Json_format_skips_attributes(string wire, string expected)
    {
        Assert.Equal(expected, await RenderJson(wire, quoted: false));
    }

    [Fact]
    public async Task Json_format_escapes_control_bytes_and_passes_high_bytes_through()
    {
        // Matches redis-cli: short escapes where JSON has them, \u00XX for the rest of C0, and
        // everything from 0x20 up copied verbatim — including bytes that are not valid UTF-8.
        byte[] payload = [(byte)'a', (byte)'\t', (byte)'b', 0x00, (byte)'z', 0xff, 0x01, (byte)'"', (byte)'\\'];

        byte[] rendered = await RespTestHarness.RenderAsync(
            Bulk(payload), sink => new JsonRenderer(sink, quotedAscii: false));

        // Read back as Latin-1, so the lone 0xff survives instead of becoming U+FFFD.
        Assert.Equal("\"a\\tb\\u0000zÿ\\u0001\\\"\\\\\"\n", Encoding.Latin1.GetString(rendered));
    }

    [Fact]
    public async Task Quoted_json_format_produces_printable_ascii()
    {
        byte[] payload = [(byte)'a', (byte)'\t', (byte)'b', 0x00, (byte)'z', 0xff, (byte)'"', (byte)'\\'];

        string actual = await RenderJson(Bulk(payload), quoted: true);

        Assert.Equal("\"a\\\\tb\\\\x00z\\\\xff\\\\\\\"\\\\\\\\\"\n", actual);
        Assert.All(actual.TrimEnd('\n'), c => Assert.InRange(c, ' ', '~'));
    }

    [Fact]
    public async Task Quoted_json_format_round_trips_through_a_json_parser()
    {
        // redis-cli emits `"a\\"b"` here: it escapes the backslash that sdscatrepr put in front of
        // the quote but not the quote itself, so the string ends early and the document does not
        // parse. This is the deviation that gives --quoted-json its reason to exist.
        byte[] payload = Encoding.ASCII.GetBytes("a\"b");

        string actual = await RenderJson(Bulk(payload), quoted: true);

        Assert.Equal("\"a\\\\\\\"b\"\n", actual);
        Assert.Equal("a\\\"b", JsonSerializer.Deserialize<string>(actual));
    }

    [Theory]
    [InlineData("+OK\\r\\n")]
    [InlineData("$5\\r\\nhello\\r\\n")]
    [InlineData(":42\\r\\n")]
    [InlineData(",inf\\r\\n")]
    [InlineData("_\\r\\n")]
    [InlineData("#t\\r\\n")]
    [InlineData("-ERR bad\\r\\n")]
    [InlineData("(3492890328409238509324850943850943825024385\\r\\n")]
    [InlineData("*3\\r\\n:1\\r\\n*2\\r\\n:2\\r\\n,inf\\r\\n-ERR bad\\r\\n")]
    [InlineData("%2\\r\\n:0\\r\\n_\\r\\n$1\\r\\nk\\r\\n~2\\r\\n#t\\r\\n#f\\r\\n")]
    [InlineData("|1\\r\\n$1\\r\\na\\r\\n:1\\r\\n%1\\r\\n$1\\r\\nk\\r\\n$1\\r\\nv\\r\\n")]
    public async Task Json_output_is_always_a_single_valid_document(string wire)
    {
        string json = await RenderJson(wire, quoted: false);

        // Throws on anything malformed, and rejects trailing content — so a skipped attribute that
        // still emitted a document would fail here.
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.EndsWith("\n", json);
    }

    [Theory]
    [InlineData("+OK\\r\\n", "\"OK\"\n")]
    [InlineData("$5\\r\\nhello\\r\\n", "\"hello\"\n")]
    [InlineData("=29\\r\\ntxt:This is a verbatim\nstring\\r\\n", "\"This is a verbatim\\nstring\"\n")]
    [InlineData(":12345\\r\\n", "12345\n")]
    [InlineData(",3.141\\r\\n", "3.141\n")]
    [InlineData(",inf\\r\\n", "inf\n")]
    [InlineData("_\\r\\n", "NULL\n")]
    [InlineData("#t\\r\\n", "true\n")]
    [InlineData("#f\\r\\n", "false\n")]
    [InlineData("-ERR bad\\r\\n", "ERROR,\"ERR bad\"\n")]
    [InlineData("!9\\r\\nBAD thing\\r\\n", "ERROR,\"BAD thing\"\n")]
    [InlineData("*0\\r\\n", "\n")]
    [InlineData("*3\\r\\n:0\\r\\n:1\\r\\n:2\\r\\n", "0,1,2\n")]
    [InlineData("%3\\r\\n:0\\r\\n#f\\r\\n:1\\r\\n#t\\r\\n:2\\r\\n#f\\r\\n", "0,false,1,true,2,false\n")]
    [InlineData("%2\\r\\n$2\\r\\nf1\\r\\n$2\\r\\nv1\\r\\n$2\\r\\nf2\\r\\n$2\\r\\nv2\\r\\n", "\"f1\",\"v1\",\"f2\",\"v2\"\n")]
    // Nested aggregates are flattened, and an empty one still occupies its comma slot.
    [InlineData("*2\\r\\n*2\\r\\n$2\\r\\nm1\\r\\n,1.5\\r\\n*2\\r\\n$2\\r\\nm2\\r\\n,2\\r\\n", "\"m1\",1.5,\"m2\",2\n")]
    [InlineData("*3\\r\\n:1\\r\\n*0\\r\\n:2\\r\\n", "1,,2\n")]
    // Attributes are skipped here too.
    [InlineData("|1\\r\\n$1\\r\\nk\\r\\n:1\\r\\n*2\\r\\n:1\\r\\n:2\\r\\n", "1,2\n")]
    public async Task Csv_format(string wire, string expected)
    {
        byte[] rendered = await RespTestHarness.RenderAsync(
            RespTestHarness.Wire(wire), sink => new CsvRenderer(sink));

        Assert.Equal(expected, RespTestHarness.Text(rendered));
    }

    [Fact]
    public async Task Csv_format_escapes_binary_payloads_like_sdscatrepr()
    {
        byte[] payload = [(byte)'a', (byte)'\t', (byte)'b', 0x00, (byte)'z', 0xff];

        byte[] rendered = await RespTestHarness.RenderAsync(Bulk(payload), sink => new CsvRenderer(sink));

        Assert.Equal("\"a\\tb\\x00z\\xff\"\n", RespTestHarness.Text(rendered));
    }

    [Theory]
    [InlineData(OutputFormat.Json)]
    [InlineData(OutputFormat.QuotedJson)]
    [InlineData(OutputFormat.Csv)]
    public async Task A_streamed_body_renders_the_same_as_a_buffered_one(OutputFormat format)
    {
        byte[] payload = new byte[4096];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)i;
        }

        byte[] wire = Bulk(payload);
        byte[] streamed = await RespTestHarness.RenderAsync(wire, Renderer, streamThreshold: 100);
        byte[] buffered = await RespTestHarness.RenderAsync(wire, Renderer, streamThreshold: long.MaxValue);

        Assert.Equal(Convert.ToHexString(buffered), Convert.ToHexString(streamed));

        IRespVisitor Renderer(OutputSink sink) =>
            ReplyRenderer.Create(format, sink, colors: false, "\n"u8.ToArray(), "\n"u8.ToArray());
    }

    private static async Task<string> RenderJson(string wire, bool quoted) =>
        await RenderJson(RespTestHarness.Wire(wire), quoted);

    private static async Task<string> RenderJson(byte[] wire, bool quoted)
    {
        byte[] rendered = await RespTestHarness.RenderAsync(wire, sink => new JsonRenderer(sink, quoted));
        return RespTestHarness.Text(rendered);
    }

    /// <summary>Frames arbitrary bytes as a bulk string, which a wire spec string cannot express.</summary>
    private static byte[] Bulk(byte[] payload) =>
        [.. Encoding.ASCII.GetBytes($"${payload.Length}\r\n"), .. payload, .. "\r\n"u8];
}
