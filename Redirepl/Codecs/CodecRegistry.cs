using System.IO.Compression;
using System.Security.Cryptography;
using K4os.Compression.LZ4;
using K4os.Compression.LZ4.Streams;
using ZstdSharp;

namespace Redirepl.Codecs;

/// <summary>The byte transforms a chain can name (DESIGN.md §9.1).</summary>
public static class CodecRegistry
{
    private static readonly ICodec[] AllTransforms =
    [
        new StreamCodec("gzip", [0x1f, 0x8b],
            s => new GZipStream(s, CompressionMode.Decompress, leaveOpen: true),
            s => new GZipStream(s, CompressionMode.Compress, leaveOpen: true)),

        new StreamCodec("zlib", [],
            s => new ZLibStream(s, CompressionMode.Decompress, leaveOpen: true),
            s => new ZLibStream(s, CompressionMode.Compress, leaveOpen: true)),

        new StreamCodec("deflate", [],
            s => new DeflateStream(s, CompressionMode.Decompress, leaveOpen: true),
            s => new DeflateStream(s, CompressionMode.Compress, leaveOpen: true)),

        new StreamCodec("br", [],
            s => new BrotliStream(s, CompressionMode.Decompress, leaveOpen: true),
            s => new BrotliStream(s, CompressionMode.Compress, leaveOpen: true)),

        new StreamCodec("zstd", [0x28, 0xb5, 0x2f, 0xfd],
            s => new DecompressionStream(s, leaveOpen: true),
            s => new CompressionStream(s, leaveOpen: true)),

        new StreamCodec("lz4", [0x04, 0x22, 0x4d, 0x18],
            s => LZ4Stream.Decode(s, leaveOpen: true),
            s => LZ4Stream.Encode(s, LZ4Level.L00_FAST, leaveOpen: true)),

        new StreamCodec("base64", [],
            s => new CryptoStream(s, new FromBase64Transform(FromBase64TransformMode.IgnoreWhiteSpaces),
                CryptoStreamMode.Read, leaveOpen: true),
            s => new CryptoStream(s, new ToBase64Transform(), CryptoStreamMode.Write, leaveOpen: true)),

        new StreamCodec("hex", [],
            s => new HexDecodeStream(s),
            s => new HexEncodeStream(s)),
    ];

    /// <summary>Formatter names, i.e. the terminal presenters a chain may end with.</summary>
    public static IReadOnlyList<string> FormatterNames { get; } = ["json", "utf8", "hex", "raw"];

    public static IReadOnlyList<ICodec> Transforms => AllTransforms;

    /// <summary>Names that only ever mean a transform, used by the chain parser.</summary>
    public static IEnumerable<string> TransformNames => AllTransforms.Select(c => c.Name);

    /// <summary>
    /// Transforms that <c>auto</c> can detect, i.e. those with magic bytes. Ordered longest-magic
    /// first so a longer signature is never shadowed by a shorter one.
    /// </summary>
    public static IReadOnlyList<ICodec> Sniffable { get; } =
        [.. AllTransforms.Where(c => !c.Magic.IsEmpty).OrderByDescending(c => c.Magic.Length)];

    public static ICodec? Find(string name)
    {
        foreach (ICodec codec in AllTransforms)
        {
            if (string.Equals(codec.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return codec;
            }
        }

        return null;
    }

    /// <summary>
    /// True when <paramref name="name"/> names any codec. The REPL uses this to decide whether a
    /// trailing <c>| …</c> is a codec chain or an ordinary argument (DESIGN.md §9.3).
    /// </summary>
    public static bool IsKnownName(string name) =>
        string.Equals(name, "auto", StringComparison.OrdinalIgnoreCase) ||
        Find(name) is not null ||
        FormatterNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    private sealed class StreamCodec(
        string name,
        byte[] magic,
        Func<Stream, Stream> decode,
        Func<Stream, Stream> encode) : ICodec
    {
        private readonly byte[] _magic = magic;

        public string Name => name;

        public ReadOnlySpan<byte> Magic => _magic;

        public Stream Wrap(Stream stream, CodecDirection direction) =>
            direction == CodecDirection.Decode ? decode(stream) : encode(stream);
    }
}
