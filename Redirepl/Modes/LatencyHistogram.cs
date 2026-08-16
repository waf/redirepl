namespace Redirepl.Modes;

/// <summary>
/// Fixed-size latency histogram in microseconds, for the percentiles <c>--latency</c> reports.
/// </summary>
/// <remarks>
/// Two tiers, because latency is reported to 1 µs and spans six orders of magnitude: 1 µs buckets
/// up to 100 ms, where the interesting variation is, then 1 ms buckets out to a minute, then a
/// single overflow bucket. That is ~160k counters — a fixed 1.3 MB with no allocation in the
/// sampling loop, rather than the unbounded sample list an exact percentile would need. redis-cli
/// solves the same problem with hdr_histogram; this is the same trade with a much smaller
/// dependency surface.
/// </remarks>
internal sealed class LatencyHistogram
{
    private const int FineBuckets = 100_000;      // 0 … 99_999 µs, 1 µs apart
    private const int CoarseBuckets = 59_900;     // 100 ms … 59.999 s, 1 ms apart
    private const long CoarseFloorMicroseconds = FineBuckets;
    private const long OverflowMicroseconds = 60L * 1_000_000;

    private readonly long[] _fine = new long[FineBuckets];
    private readonly long[] _coarse = new long[CoarseBuckets];
    private long _overflow;

    public long Count { get; private set; }

    public long MinMicroseconds { get; private set; }

    public long MaxMicroseconds { get; private set; }

    public double AverageMicroseconds => Count == 0 ? 0 : (double)_total / Count;

    private long _total;

    public void Add(long microseconds)
    {
        if (microseconds < 0)
        {
            microseconds = 0;
        }

        if (Count == 0)
        {
            MinMicroseconds = microseconds;
            MaxMicroseconds = microseconds;
        }
        else
        {
            MinMicroseconds = Math.Min(MinMicroseconds, microseconds);
            MaxMicroseconds = Math.Max(MaxMicroseconds, microseconds);
        }

        Count++;
        _total += microseconds;

        if (microseconds < CoarseFloorMicroseconds)
        {
            _fine[microseconds]++;
        }
        else if (microseconds < OverflowMicroseconds)
        {
            _coarse[(microseconds / 1000) - (CoarseFloorMicroseconds / 1000)]++;
        }
        else
        {
            _overflow++;
        }
    }

    public void Reset()
    {
        Array.Clear(_fine);
        Array.Clear(_coarse);
        _overflow = 0;
        Count = 0;
        _total = 0;
        MinMicroseconds = 0;
        MaxMicroseconds = 0;
    }

    /// <summary>
    /// The smallest observed latency at or below which <paramref name="percentile"/>% of samples
    /// fall. Returns the maximum for 100, and 0 when nothing has been sampled.
    /// </summary>
    public long PercentileMicroseconds(double percentile)
    {
        if (Count == 0)
        {
            return 0;
        }

        // Ceiling, so p50 of two samples is the higher one — the same "at least this many samples
        // are covered" reading hdr_histogram gives.
        long rank = (long)Math.Ceiling(percentile / 100 * Count);
        rank = Math.Clamp(rank, 1, Count);

        long seen = 0;
        for (int bucket = 0; bucket < _fine.Length; bucket++)
        {
            seen += _fine[bucket];
            if (seen >= rank)
            {
                return bucket;
            }
        }

        for (int bucket = 0; bucket < _coarse.Length; bucket++)
        {
            seen += _coarse[bucket];
            if (seen >= rank)
            {
                // The bucket's upper edge: a coarse bucket covers a whole millisecond, and
                // reporting the smaller edge would understate the percentile.
                return CoarseFloorMicroseconds + ((bucket + 1) * 1000L) - 1;
            }
        }

        return MaxMicroseconds;
    }
}
