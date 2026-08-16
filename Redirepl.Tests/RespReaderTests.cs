using System.IO.Pipelines;
using System.Text;
using Redirepl.Protocol;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// Parser coverage for all 16 RESP3 wire types, driven from canned bytes so the frames the live
/// server will not emit on demand (big numbers, attributes, pushes) are still exercised
/// (DESIGN.md §4.2, §12).
/// </summary>
public sealed class RespReaderTests
{
    [Theory]
    [InlineData("+OK\r\n", RespType.SimpleString)]
    [InlineData("-ERR bad\r\n", RespType.SimpleError)]
    [InlineData(":42\r\n", RespType.Integer)]
    [InlineData("$5\r\nhello\r\n", RespType.BulkString)]
    [InlineData("*2\r\n:1\r\n:2\r\n", RespType.Array)]
    [InlineData("_\r\n", RespType.Null)]
    [InlineData("#t\r\n", RespType.Boolean)]
    [InlineData(",3.14\r\n", RespType.Double)]
    [InlineData("(3492890328409238509324850943850943825024385\r\n", RespType.BigNumber)]
    [InlineData("!9\r\nBAD thing\r\n", RespType.BulkError)]
    [InlineData("=15\r\ntxt:Some string\r\n", RespType.VerbatimString)]
    [InlineData("%1\r\n+a\r\n:1\r\n", RespType.Map)]
    [InlineData("~2\r\n+a\r\n+b\r\n", RespType.Set)]
    [InlineData(">2\r\n+a\r\n+b\r\n", RespType.Push)]
    public async Task Reads_every_resp3_type(string wire, RespType expected)
    {
        Assert.Equal(expected, await RespTestHarness.ReadTypeAsync(Encoding.UTF8.GetBytes(wire)));
    }

    [Fact]
    public async Task Parses_scalar_payloads()
    {
        Assert.Equal("OK", (await Read("+OK\r\n")).Text);
        Assert.Equal("ERR bad", (await Read("-ERR bad\r\n")).Text);
        Assert.Equal(42, (await Read(":42\r\n")).Integer);
        Assert.Equal("hello", (await Read("$5\r\nhello\r\n")).Text);
        Assert.True((await Read("#t\r\n")).Boolean);
        Assert.False((await Read("#f\r\n")).Boolean);
        Assert.Equal("3.14", (await Read(",3.14\r\n")).Text);
        Assert.Equal("inf", (await Read(",inf\r\n")).Text);
        Assert.Equal(
            "3492890328409238509324850943850943825024385",
            (await Read("(3492890328409238509324850943850943825024385\r\n")).Text);
    }

    [Fact]
    public async Task Splits_the_verbatim_encoding_prefix_off_the_payload()
    {
        RespValue value = await Read("=15\r\ntxt:Some string\r\n");

        Assert.Equal(RespType.VerbatimString, value.Type);
        Assert.Equal("txt", value.VerbatimEncoding);
        Assert.Equal("Some string", value.Text);
    }

    [Fact]
    public async Task Reads_nested_aggregates()
    {
        RespValue value = await Read("*3\r\n:1\r\n*2\r\n:2\r\n:3\r\n$1\r\nx\r\n");

        Assert.Equal(RespType.Array, value.Type);
        Assert.Equal(3, value.Items!.Length);
        Assert.Equal(1, value.Items[0].Integer);
        Assert.Equal(RespType.Array, value.Items[1].Type);
        Assert.Equal(3, value.Items[1].Items![1].Integer);
        Assert.Equal("x", value.Items[2].Text);
    }

    [Fact]
    public async Task Map_counts_are_pairs_not_elements()
    {
        RespValue value = await Read("%2\r\n+a\r\n:1\r\n+b\r\n:2\r\n");

        Assert.Equal(RespType.Map, value.Type);
        Assert.Equal(4, value.Items!.Length);
        Assert.Equal(1, value["a"]!.Integer);
        Assert.Equal(2, value["b"]!.Integer);
    }

    [Fact]
    public async Task Attribute_decorates_the_following_reply_instead_of_ending_it()
    {
        RespValue value = await Read("|1\r\n+ttl\r\n:60\r\n+OK\r\n");

        Assert.Equal(RespType.SimpleString, value.Type);
        Assert.Equal("OK", value.Text);
        Assert.NotNull(value.Attributes);
        Assert.Equal(60, value.Attributes!["ttl"]!.Integer);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task A_nested_attribute_does_not_consume_an_element_of_its_aggregate(int chunkSize)
    {
        // The RESP3 spec's own example (§Attributes): a three-element array in which the third
        // element carries a ttl attribute. Counting the attribute as an element would stop the
        // array one value early and leave `:3` to be misread as the start of the next reply —
        // i.e. it would desynchronise the connection, not just render oddly.
        RespValue value = await RespTestHarness.ReadValueAsync(
            RespTestHarness.Wire("*3\\r\\n:1\\r\\n:2\\r\\n|1\\r\\n+ttl\\r\\n:3600\\r\\n:3\\r\\n"), chunkSize);

        Assert.Equal(RespType.Array, value.Type);
        Assert.Equal(3, value.Items!.Length);
        Assert.Equal([1, 2, 3], value.Items.Select(item => item.Integer));

        Assert.Null(value.Items[1].Attributes);
        Assert.Equal(3600, value.Items[2].Attributes!["ttl"]!.Integer);
    }

    [Fact]
    public async Task Empty_aggregates_round_trip()
    {
        Assert.Empty((await Read("*0\r\n")).Items!);
        Assert.Empty((await Read("%0\r\n")).Items!);
        Assert.Empty((await Read("~0\r\n")).Items!);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public async Task Parsing_resumes_correctly_when_bytes_arrive_a_few_at_a_time(int chunkSize)
    {
        const string wire = "*4\r\n:1\r\n$5\r\nhello\r\n%1\r\n+k\r\n=15\r\ntxt:Some string\r\n~2\r\n#t\r\n,inf\r\n";

        RespValue value = await RespTestHarness.ReadValueAsync(Encoding.UTF8.GetBytes(wire), chunkSize);

        Assert.Equal(4, value.Items!.Length);
        Assert.Equal(1, value.Items[0].Integer);
        Assert.Equal("hello", value.Items[1].Text);
        Assert.Equal("Some string", value.Items[2]["k"]!.Text);
        Assert.True(value.Items[3].Items![0].Boolean);
        Assert.Equal("inf", value.Items[3].Items![1].Text);
    }

    [Fact]
    public async Task Bulk_strings_are_binary_safe()
    {
        byte[] payload = new byte[256];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)i;
        }

        byte[] wire = [.. Encoding.ASCII.GetBytes($"${payload.Length}\r\n"), .. payload, .. "\r\n"u8];

        RespValue value = await RespTestHarness.ReadValueAsync(wire);

        Assert.Equal(payload, value.Bytes.ToArray());
    }

    [Fact]
    public async Task Embedded_crlf_does_not_terminate_a_bulk_string()
    {
        RespValue value = await Read("$5\r\na\r\nb\0\r\n");

        Assert.Equal("a\r\nb\0", value.Text);
    }

    [Theory]
    [InlineData("$-1\r\n", "legacy RESP2 null")]
    [InlineData("*-1\r\n", "legacy RESP2 null")]
    public async Task Legacy_resp2_nulls_are_rejected(string wire, string expectedFragment)
    {
        RespProtocolException error = await Assert.ThrowsAsync<RespProtocolException>(
            () => RespTestHarness.ReadValueAsync(Encoding.UTF8.GetBytes(wire)));

        Assert.Contains(expectedFragment, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unknown_type_byte_is_a_protocol_error()
    {
        RespProtocolException error = await Assert.ThrowsAsync<RespProtocolException>(
            () => RespTestHarness.ReadValueAsync("@nope\r\n"u8.ToArray()));

        Assert.Contains("Unknown RESP type byte", error.Message);
    }

    /// <summary>
    /// Both directions read one shared table (RespTypeExtensions.WireBytes), so this is what keeps
    /// an edit to it from silently renumbering the enum. It also covers every byte that is *not* a
    /// type byte, which is the half a round-trip test would otherwise miss.
    /// </summary>
    [Fact]
    public void A_wire_byte_round_trips_through_its_RespType()
    {
        foreach (RespType type in Enum.GetValues<RespType>())
        {
            Assert.Equal(type, RespReader.MapPrefix(type.WireByte()));
        }

        var typeBytes = Enum.GetValues<RespType>().Select(t => t.WireByte()).ToHashSet();
        Assert.Equal(Enum.GetValues<RespType>().Length, typeBytes.Count);

        for (int prefix = 0; prefix <= byte.MaxValue; prefix++)
        {
            if (!typeBytes.Contains((byte)prefix))
            {
                Assert.Throws<RespProtocolException>(() => RespReader.MapPrefix((byte)prefix));
            }
        }
    }

    [Fact]
    public async Task Unbounded_streamed_aggregates_are_rejected_with_a_clear_message()
    {
        RespProtocolException error = await Assert.ThrowsAsync<RespProtocolException>(
            () => RespTestHarness.ReadValueAsync("*?\r\n"u8.ToArray()));

        Assert.Contains("not supported", error.Message);
    }

    [Fact]
    public async Task Truncated_reply_reports_a_closed_connection()
    {
        RespProtocolException error = await Assert.ThrowsAsync<RespProtocolException>(
            () => RespTestHarness.ReadValueAsync("*2\r\n:1\r\n"u8.ToArray()));

        Assert.Contains("closed", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Large_payloads_are_streamed_rather_than_buffered()
    {
        byte[] payload = Encoding.ASCII.GetBytes(new string('z', 4096));
        byte[] wire = [.. Encoding.ASCII.GetBytes($"${payload.Length}\r\n"), .. payload, .. "\r\n"u8];

        var visitor = new RecordingVisitor();
        await ReadWithVisitor(wire, visitor, streamThreshold: 64);

        Assert.True(visitor.SawStreamedBody);
        Assert.Equal(payload.Length, visitor.StreamedLength);
        Assert.Equal(payload, visitor.StreamedBytes);
    }

    [Fact]
    public async Task A_partially_consumed_streamed_body_does_not_poison_the_connection()
    {
        byte[] payload = Encoding.ASCII.GetBytes(new string('q', 4096));
        byte[] wire =
        [
            .. Encoding.ASCII.GetBytes($"${payload.Length}\r\n"),
            .. payload,
            .. "\r\n"u8,
            .. "+SECOND\r\n"u8,
        ];

        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(wire);
        await pipe.Writer.CompleteAsync();

        var reader = new RespReader(pipe.Reader, streamThreshold: 64);

        // Read only the first few bytes of the body and abandon the rest.
        await reader.ReadReplyAsync(new RecordingVisitor { StreamedBytesToRead = 10 }, CancellationToken.None);

        var second = new RespValueBuilder();
        await reader.ReadReplyAsync(second, CancellationToken.None);

        Assert.Equal("SECOND", second.Result.Text);
    }

    [Fact]
    public async Task Verbatim_encoding_is_available_on_streamed_bodies_too()
    {
        string content = new('m', 4096);
        byte[] wire = Encoding.ASCII.GetBytes($"={content.Length + 4}\r\nmkd:{content}\r\n");

        var visitor = new RecordingVisitor();
        await ReadWithVisitor(wire, visitor, streamThreshold: 64);

        Assert.True(visitor.SawStreamedBody);
        Assert.Equal("mkd", Encoding.ASCII.GetString(visitor.StreamedVerbatimEncoding));
        Assert.Equal(content.Length, visitor.StreamedLength);
    }

    private static Task<RespValue> Read(string wire) =>
        RespTestHarness.ReadValueAsync(Encoding.UTF8.GetBytes(wire));

    private static async Task ReadWithVisitor(byte[] wire, IRespVisitor visitor, long streamThreshold)
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(wire);
        await pipe.Writer.CompleteAsync();

        var reader = new RespReader(pipe.Reader, streamThreshold);
        await reader.ReadReplyAsync(visitor, CancellationToken.None);
    }

    private sealed class RecordingVisitor : IRespVisitor
    {
        private readonly MemoryStream _streamed = new();

        public bool SawStreamedBody { get; private set; }

        public long StreamedLength { get; private set; }

        public byte[] StreamedBytes => _streamed.ToArray();

        public byte[] StreamedVerbatimEncoding { get; private set; } = [];

        /// <summary>When set, stop after this many bytes to prove the reader drains the rest.</summary>
        public int StreamedBytesToRead { get; init; } = int.MaxValue;

        public void OnReplyStart()
        {
        }

        public void OnReplyEnd()
        {
        }

        public void OnScalar(in RespScalar value)
        {
        }

        public void OnAggregateStart(RespType type, long count)
        {
        }

        public void OnAggregateEnd(RespType type)
        {
        }

        public async ValueTask OnStreamedStringAsync(
            RespType type,
            long length,
            ReadOnlyMemory<byte> verbatimEncoding,
            PipeReader body,
            CancellationToken cancellationToken)
        {
            SawStreamedBody = true;
            StreamedLength = length;
            StreamedVerbatimEncoding = verbatimEncoding.ToArray();

            while (_streamed.Length < StreamedBytesToRead)
            {
                ReadResult result = await body.ReadAsync(cancellationToken);
                foreach (ReadOnlyMemory<byte> segment in result.Buffer)
                {
                    _streamed.Write(segment.Span);
                }

                body.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted)
                {
                    return;
                }
            }
        }
    }
}
