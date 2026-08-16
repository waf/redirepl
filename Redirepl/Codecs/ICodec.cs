namespace Redirepl.Codecs;

/// <summary>Which way a codec is being applied.</summary>
public enum CodecDirection
{
    /// <summary>Wrap a readable stream so reads yield decoded bytes.</summary>
    Decode,

    /// <summary>Wrap a writable stream so writes are encoded into it.</summary>
    Encode,
}

/// <summary>
/// A byte transform in a codec chain — compression, or a textual encoding (DESIGN.md §9.1, D4).
/// </summary>
/// <remarks>
/// Everything is <see cref="Stream"/>-composable so a chain can be applied to a value as it
/// streams off the socket, rather than after buffering it. Wrappers must always leave the
/// underlying stream open: redirepl owns those lifetimes, and the innermost stream is usually the
/// reply body or the output sink.
/// </remarks>
public interface ICodec
{
    /// <summary>Chain name as the user types it, e.g. <c>gzip</c>.</summary>
    string Name { get; }

    /// <summary>
    /// Magic bytes identifying this format, for <c>auto</c> sniffing. Empty when the format has no
    /// recognisable prefix (brotli, base64, hex), which excludes it from sniffing.
    /// </summary>
    ReadOnlySpan<byte> Magic { get; }

    Stream Wrap(Stream stream, CodecDirection direction);
}
