using System.IO.Pipelines;
using System.Text;
using BenchmarkDotNet.Attributes;
using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Benchmarks;

/// <summary>
/// Parse plus render, end to end over canned wire bytes: <see cref="RespReader"/> feeding each of
/// the four output formats.
/// </summary>
/// <remarks>
/// Canned rather than live, so the number is the parser and renderer rather than the network. The
/// three replies are the shapes that exercise different paths — a flat array (index column, no
/// nesting), a map (the key/value machinery every renderer has its own rule for), and one large
/// bulk string (the escape loop, on a value below the streaming threshold so it stays in the
/// buffered path).
/// </remarks>
/// <remarks>
/// <para>
/// <b>Read the short cases as shape, not as numbers.</b> Everything at ~290 µs here (the
/// <c>bulk-256k</c> row) reproduces within 0.6-2.2% between runs. Everything at ~65-110 µs — the
/// <c>array-1k</c> and <c>map-500</c> rows — does not: consecutive runs of identical code have put
/// <c>array-1k</c>/<c>tty</c> at 74 µs three times and then 106 µs, and moved
/// <c>array-1k</c>/<c>json</c> from 94 µs to 67 µs. Within any single run the standard deviation is
/// under 1%, so it is not measurement noise; BenchmarkDotNet starts a fresh process per case and
/// short benchmarks are dominated by however that one settled.
/// </para>
/// <para>
/// <c>launchCount: 3</c> was tried, on the theory that averaging across processes would cancel it.
/// It did not: two runs still spread up to 20%, and <c>array-1k</c>/<c>raw</c> — stable at 3% on a
/// single launch — became the worst case. Reverted rather than pay 3x the runtime for an effect
/// that could not be shown. Don't re-try it without a lot more samples than that.
/// </para>
/// <para>
/// The Allocated column held bit-identical through every one of those swings, which is the part
/// worth gating on.
/// </para>
/// </remarks>
[MemoryDiagnoser]
public class RenderingBenchmarks
{
    // Backpressure off: the harness writes the whole reply before reading a byte of it, so the
    // default 64 KiB pause threshold would deadlock the 256 KiB case against itself. Reused across
    // iterations rather than reallocated, so the Allocated column is the parse and the render.
    private readonly Pipe _pipe = new(new PipeOptions(
        pauseWriterThreshold: 0,
        resumeWriterThreshold: 0,
        useSynchronizationContext: false));

    private readonly OutputSink _sink = new(Stream.Null);
    private byte[] _wire = [];

    [Params("array-1k", "map-500", "bulk-256k")]
    public string Reply { get; set; } = "array-1k";

    [Params("tty", "raw", "json", "csv")]
    public string Format { get; set; } = "tty";

    private IRespVisitor Renderer { get; set; } = null!;

    [GlobalSetup]
    public void Setup()
    {
        _wire = Reply switch
        {
            "array-1k" => Array(1_000),
            "map-500" => Map(500),
            _ => Bulk(256 * 1024),
        };

        Renderer = ReplyRenderer.Create(
            Format switch
            {
                "raw" => OutputFormat.Raw,
                "json" => OutputFormat.Json,
                "csv" => OutputFormat.Csv,
                _ => OutputFormat.Tty,
            },
            _sink,
            colors: false,
            multiBulkDelimiter: "\n"u8.ToArray(),
            commandDelimiter: "\n"u8.ToArray());
    }

    [Benchmark]
    public async Task ParseAndRender()
    {
        await _pipe.Writer.WriteAsync(_wire);
        await _pipe.Writer.CompleteAsync();

        var reader = new RespReader(_pipe.Reader);
        await reader.ReadReplyAsync(Renderer, CancellationToken.None);

        // Reset at the end, not the start: a pipe can only be reset once both ends are complete,
        // and on the first iteration neither has been.
        await _pipe.Reader.CompleteAsync();
        _pipe.Reset();
    }

    [GlobalCleanup]
    public void Cleanup() => _sink.Dispose();

    private static byte[] Array(int elements)
    {
        var wire = new StringBuilder($"*{elements}\r\n");
        for (int i = 0; i < elements; i++)
        {
            string value = $"member:{i:D6}";
            wire.Append($"${value.Length}\r\n{value}\r\n");
        }

        return Encoding.UTF8.GetBytes(wire.ToString());
    }

    private static byte[] Map(int pairs)
    {
        var wire = new StringBuilder($"%{pairs}\r\n");
        for (int i = 0; i < pairs; i++)
        {
            string key = $"field:{i:D5}";
            string value = $"value-{i:D5}-with some text";
            wire.Append($"${key.Length}\r\n{key}\r\n${value.Length}\r\n{value}\r\n");
        }

        return Encoding.UTF8.GetBytes(wire.ToString());
    }

    private static byte[] Bulk(int bytes)
    {
        // Printable ASCII with a sprinkling of quotes, so the escape path does real work without
        // being the pathological all-escapes case EscapingBenchmarks already covers.
        var random = new Random(4242);
        byte[] payload = new byte[bytes];
        for (int i = 0; i < bytes; i++)
        {
            payload[i] = random.Next(32) == 0 ? (byte)'"' : (byte)random.Next(0x20, 0x7f);
        }

        byte[] header = Encoding.ASCII.GetBytes($"${bytes}\r\n");
        byte[] wire = new byte[header.Length + bytes + 2];
        header.CopyTo(wire, 0);
        payload.CopyTo(wire, header.Length);
        wire[^2] = (byte)'\r';
        wire[^1] = (byte)'\n';
        return wire;
    }
}
