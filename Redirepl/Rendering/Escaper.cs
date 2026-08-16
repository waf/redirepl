using System.Buffers;

namespace Redirepl.Rendering;

/// <summary>
/// One byte-escaping scheme: which bytes are escaped, and what each one becomes.
/// </summary>
/// <remarks>
/// Implementations are structs used as generic arguments to <see cref="Escaper.Write{TEscaper}"/>,
/// so the JIT specialises the loop per scheme and both members inline — a shared loop costs nothing
/// against the hand-written one each renderer used to carry.
/// </remarks>
internal interface IByteEscaper
{
    /// <summary>
    /// True for bytes that must not be copied through verbatim. This is the single definition of
    /// the scheme's escape set; <see cref="Escaper"/> derives its search table from it.
    /// </summary>
    static abstract bool NeedsEscape(byte value);

    /// <summary>Writes the replacement for one byte <see cref="NeedsEscape"/> selected.</summary>
    static abstract void WriteEscape(OutputSink sink, byte value);
}

/// <summary>
/// The escape loop shared by <see cref="RedisRepr"/> and <see cref="JsonRepr"/> (DESIGN.md §7.1, §7.3).
/// </summary>
/// <remarks>
/// Escaping is byte-wise and stateless, which is what lets a streamed multi-megabyte value be
/// escaped one pipe segment at a time: no escape sequence can straddle a chunk boundary.
/// </remarks>
internal static class Escaper
{
    public static void Write<TEscaper>(OutputSink sink, ReadOnlySpan<byte> payload)
        where TEscaper : struct, IByteEscaper
    {
        int literalStart = 0;
        int i = 0;

        while (i < payload.Length)
        {
            // Finding the next interesting byte is the whole cost for ordinary text, so it is a
            // vectorised search rather than a per-byte test — ~25x on payloads that need no
            // escaping at all. The scalar check in front of it is load-bearing: re-entering the
            // search once per byte of a run of escapes is ~20% *slower* than the old scalar loop
            // on binary payloads. Benchmarks/EscapingBenchmarks covers all three shapes.
            //
            // Past this point the cost is escape *density*, not the scan, and two obvious ways to
            // attack that were measured and rejected — don't re-derive them:
            //
            //   - Fusing the literal run and the escape into one GetSpan, so each escape costs one
            //     capacity check instead of two: 1.00-1.05x across densities from 0.4% to 50%.
            //   - Probing 32 bytes scalar-ly before calling IndexOfAny, on the theory that its
            //     per-call vector setup is wasted at short distances: slower at every density,
            //     0.86x at 3%. The search is already efficient over short spans.
            //
            // What remains is the memcpy of each literal run and one branch per escape, which is
            // the work itself.
            if (!TEscaper.NeedsEscape(payload[i]))
            {
                int next = payload[i..].IndexOfAny(SpecialBytes<TEscaper>.Value);
                if (next < 0)
                {
                    break;
                }

                i += next;
            }

            if (i > literalStart)
            {
                sink.Write(payload[literalStart..i]);
            }

            TEscaper.WriteEscape(sink, payload[i]);
            literalStart = ++i;
        }

        if (literalStart < payload.Length)
        {
            sink.Write(payload[literalStart..]);
        }
    }

    /// <summary>
    /// The search table for one scheme, built from its own <see cref="IByteEscaper.NeedsEscape"/>
    /// so the two can never disagree. One instance per scheme, initialised on first use.
    /// </summary>
    private static class SpecialBytes<TEscaper>
        where TEscaper : struct, IByteEscaper
    {
        public static readonly SearchValues<byte> Value = Build();

        private static SearchValues<byte> Build()
        {
            var special = new List<byte>(256);
            for (int value = 0; value <= byte.MaxValue; value++)
            {
                if (TEscaper.NeedsEscape((byte)value))
                {
                    special.Add((byte)value);
                }
            }

            return SearchValues.Create([.. special]);
        }
    }
}
