using System.IO.Pipelines;
using System.Text;
using BenchmarkDotNet.Attributes;
using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Benchmarks;

/// <summary>
/// Values large enough to take the streaming path: past
/// <see cref="RespReader.DefaultStreamThreshold"/> a bulk body is never buffered, and arrives at
/// the renderer as a bounded <see cref="PipeReader"/> instead (DESIGN.md §4.2).
/// </summary>
/// <remarks>
/// <para>
/// <b>The Allocated column is the point of this class</b>, more than the times. DESIGN.md §10 sets
/// a hard target — a 500 MB <c>GET</c> to a file must grow the managed heap by less than 16 MB —
/// and the whole visitor design exists to meet it. That target had a one-off Phase 1 measurement
/// and nothing enforcing it since. A renderer that started materialising a body it should have
/// streamed would show up here as allocation proportional to the payload.
/// </para>
/// <para>
/// <b>What that column does and does not prove.</b> It is managed-heap churn, not resident bytes:
/// pipe segments come from <see cref="System.Buffers.MemoryPool{T}"/>, so a pipe holding the whole
/// value costs almost nothing here. Measured, the 1 MiB buffered control allocates the same ~1 KB
/// as everything else while necessarily holding all 1 MiB. So this catches a renderer that copies
/// the payload onto the heap; it does not on its own establish the peak-residency claim. The
/// end-to-end number for that is ServerBenchmarks' 48 MiB <c>GET</c>, which goes through a real
/// socket and the receive pump rather than a pipe fed from an array.
/// </para>
/// <para>
/// The bytes are fed in by a concurrent producer in socket-sized chunks rather than written all at
/// once as <see cref="RenderingBenchmarks"/> does, because that is the shape a connection has —
/// the renderer consumes while the producer is still writing. Note it is the consumer keeping up
/// that keeps the pipe small, not the default <c>PauseWriterThreshold</c>: that was measured not
/// to bound this pipe at all, and the buffered control drives it to the full payload size.
/// </para>
/// <para>
/// 1 MiB is the control. The threshold test is <c>length &gt; StreamThreshold</c>, so a value of
/// exactly 1 MiB is the largest one still buffered — it is here to show what the streaming path
/// costs relative to the path it replaces, at the same size. <c>Setup</c> asserts which path each
/// size actually takes rather than trusting the arithmetic.
/// </para>
/// </remarks>
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 8)]
public class LargeValueBenchmarks
{
    private const int ChunkSize = 64 * 1024;

    private readonly Pipe _pipe = new();
    private readonly OutputSink _sink = new(Stream.Null);
    private byte[] _wire = [];
    private IRespVisitor _renderer = null!;

    /// <summary>Payload size. 1 is the buffered control; everything above it streams.</summary>
    [Params(1, 2, 16, 48)]
    public int Megabytes { get; set; }

    [Params("raw", "tty", "json")]
    public string Format { get; set; } = "raw";

    [GlobalSetup]
    public void Setup()
    {
        _wire = BuildBulkReply(Megabytes * 1024 * 1024);

        // Which path a value takes is the entire premise of this class, and it turns on an
        // exclusive comparison against the threshold that is easy to be one byte wrong about. So
        // it is checked rather than assumed: 1 MiB is exactly the threshold and stays buffered.
        bool expectedToStream = Megabytes * 1024L * 1024 > RespReader.DefaultStreamThreshold;
        if (Streams(_wire) != expectedToStream)
        {
            throw new InvalidOperationException(
                $"{Megabytes} MiB was expected to " + (expectedToStream ? "stream" : "stay buffered") +
                " and did the opposite, so this benchmark is not measuring what it claims.");
        }

        _renderer = ReplyRenderer.Create(
            Format switch
            {
                "tty" => OutputFormat.Tty,
                "json" => OutputFormat.Json,
                _ => OutputFormat.Raw,
            },
            _sink,
            colors: false,
            multiBulkDelimiter: "\n"u8.ToArray(),
            commandDelimiter: "\n"u8.ToArray());
    }

    [Benchmark]
    public async Task ReadAndRender()
    {
        Task producer = FeedAsync(_pipe.Writer, _wire);

        var reader = new RespReader(_pipe.Reader);
        await reader.ReadReplyAsync(_renderer, CancellationToken.None);

        await _pipe.Reader.CompleteAsync();
        await producer;
        _pipe.Reset();
    }

    [GlobalCleanup]
    public void Cleanup() => _sink.Dispose();

    /// <summary>
    /// Whether <see cref="RespReader"/> hands this reply over as a streamed body.
    /// </summary>
    /// <remarks>
    /// Runs on an unbounded pipe with everything written up front. That is the wrong shape for
    /// measuring, but it is the right one for probing: the buffered path needs the whole value
    /// resident before the visitor sees any of it, so on a bounded pipe a value large enough to
    /// exhaust the pause threshold would deadlock instead of answering the question.
    /// </remarks>
    private static bool Streams(byte[] wire)
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0, resumeWriterThreshold: 0));
        pipe.Writer.WriteAsync(wire).AsTask().GetAwaiter().GetResult();
        pipe.Writer.Complete();

        var probe = new StreamProbe();
        new RespReader(pipe.Reader).ReadReplyAsync(probe, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        pipe.Reader.Complete();

        return probe.Streamed;
    }

    private sealed class StreamProbe : IRespVisitor
    {
        public bool Streamed { get; private set; }

        public void OnReplyStart() { }

        public void OnReplyEnd() { }

        public void OnScalar(in RespScalar value) { }

        public void OnAggregateStart(RespType type, long count) { }

        public void OnAggregateEnd(RespType type) { }

        public ValueTask OnStreamedStringAsync(
            RespType type,
            long length,
            ReadOnlyMemory<byte> verbatimEncoding,
            PipeReader body,
            CancellationToken cancellationToken)
        {
            Streamed = true;
            return new ValueTask(body.CopyToAsync(Stream.Null, cancellationToken));
        }
    }

    /// <summary>Feeds the reply in socket-sized chunks, concurrently with the renderer draining it.</summary>
    private static async Task FeedAsync(PipeWriter writer, byte[] wire)
    {
        for (int offset = 0; offset < wire.Length; offset += ChunkSize)
        {
            int take = Math.Min(ChunkSize, wire.Length - offset);
            FlushResult flush = await writer.WriteAsync(wire.AsMemory(offset, take)).ConfigureAwait(false);
            if (flush.IsCompleted)
            {
                break;
            }
        }

        await writer.CompleteAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// A bulk-string reply of <paramref name="bytes"/> printable ASCII, one byte in 32 a quote so
    /// the escaping renderers do proportionate work rather than skipping the whole payload.
    /// </summary>
    internal static byte[] BuildBulkReply(int bytes)
    {
        // Tiled from one pattern: filling 48 MiB a byte at a time from Random takes longer than
        // the benchmark it is setting up.
        var random = new Random(4242);
        byte[] pattern = new byte[ChunkSize];
        for (int i = 0; i < pattern.Length; i++)
        {
            pattern[i] = random.Next(32) == 0 ? (byte)'"' : (byte)random.Next(0x20, 0x7f);
        }

        byte[] header = Encoding.ASCII.GetBytes($"${bytes}\r\n");
        byte[] wire = new byte[header.Length + bytes + 2];
        header.CopyTo(wire, 0);

        for (int offset = 0; offset < bytes; offset += pattern.Length)
        {
            pattern.AsSpan(0, Math.Min(pattern.Length, bytes - offset)).CopyTo(wire.AsSpan(header.Length + offset));
        }

        wire[^2] = (byte)'\r';
        wire[^1] = (byte)'\n';
        return wire;
    }
}
