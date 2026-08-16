using System.Buffers;
using System.Text;
using BenchmarkDotNet.Attributes;
using Redirepl.Rendering;

namespace Redirepl.Benchmarks;

/// <summary>
/// The <c>sdscatrepr</c> and JSON escapes, over the three payload shapes that behave differently.
/// </summary>
/// <remarks>
/// <para>
/// The distinction that matters is how <em>dense</em> the escapes are, not how long the value is.
/// Ordinary text escapes nothing and is dominated by the scan; JSON text hits a quote every few
/// bytes; binary escapes roughly two bytes in three. An optimisation that only helps the first
/// shape can easily cost the third, which is exactly what happened when the vectorised scan was
/// first written (see Escaper).
/// </para>
/// <para>
/// Output goes to <see cref="Stream.Null"/>, so what is measured is the escape loop rather than a
/// growing buffer.
/// </para>
/// <para>
/// <b>These payloads are ~200 KB and therefore cache-resident, which flatters all of them.</b> Read
/// the rows against each other, not as absolute throughput: the no-escape row reports ~36 GB/s
/// here, and the identical path over 4 MiB manages ~1.6 GB/s. That gap is L2 versus L3, not
/// anything about escaping. <see cref="LargeValueBenchmarks"/> is where the out-of-cache numbers
/// live.
/// </para>
/// </remarks>
[MemoryDiagnoser]
public class EscapingBenchmarks
{
    private readonly OutputSink _sink = new(Stream.Null);
    private byte[] _payload = [];
    private ReadOnlySequence<byte> _sequence;

    /// <summary>Which payload shape this iteration escapes.</summary>
    [Params("ascii", "json", "binary")]
    public string Shape { get; set; } = "ascii";

    [GlobalSetup]
    public void Setup()
    {
        _payload = Shape switch
        {
            "ascii" => Encoding.UTF8.GetBytes(Repeat("the quick brown fox jumps over the lazy dog 0123456789 ", 4000)),
            "json" => Encoding.UTF8.GetBytes(Repeat("{\"id\":12345,\"name\":\"widget\",\"tags\":[\"a\",\"b\"]},", 4000)),
            _ => RandomBytes(200_000),
        };

        _sequence = new ReadOnlySequence<byte>(_payload);
    }

    [Benchmark(Baseline = true, Description = "sdscatrepr (TTY, CSV)")]
    public void RedisEscape() => RedisRepr.WriteEscaped(_sink, _payload);

    [Benchmark(Description = "sdscatrepr + quotes")]
    public void RedisQuoted() => RedisRepr.WriteQuoted(_sink, _sequence);

    [Benchmark(Description = "JSON string escape")]
    public void JsonEscape() => JsonRepr.WriteQuoted(_sink, _sequence, quotedAscii: false);

    [Benchmark(Description = "--quoted-json escape")]
    public void QuotedJsonEscape() => JsonRepr.WriteQuoted(_sink, _sequence, quotedAscii: true);

    [GlobalCleanup]
    public void Cleanup() => _sink.Dispose();

    private static string Repeat(string text, int times) => string.Concat(Enumerable.Repeat(text, times));

    private static byte[] RandomBytes(int count)
    {
        // Fixed seed: the escape density has to be the same on every run, or the numbers are not
        // comparable between them.
        var random = new Random(12345);
        byte[] bytes = new byte[count];
        random.NextBytes(bytes);
        return bytes;
    }
}
