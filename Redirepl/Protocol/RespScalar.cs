using System.Buffers;

namespace Redirepl.Protocol;

/// <summary>
/// A single non-aggregate RESP value handed to an <see cref="IRespVisitor"/>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Payload"/> points straight into the connection's input pipe — no copy is made. It is
/// only valid for the duration of the <see cref="IRespVisitor.OnScalar"/> call; a visitor that
/// needs to retain the bytes must copy them.
/// </para>
/// <para>
/// The payload is always the raw wire text, so full type fidelity is preserved for rendering:
/// a <see cref="RespType.Double"/> keeps the server's exact formatting (including
/// <c>inf</c>/<c>-inf</c>/<c>nan</c>) and a <see cref="RespType.VerbatimString"/> has its 4-byte
/// <c>txt:</c> prefix split out into <see cref="VerbatimEncoding"/> rather than left inline.
/// </para>
/// </remarks>
public readonly struct RespScalar
{
    public RespScalar(
        RespType type,
        ReadOnlySequence<byte> payload,
        long integer = 0,
        bool boolean = false,
        ReadOnlySequence<byte> verbatimEncoding = default)
    {
        Type = type;
        Payload = payload;
        Integer = integer;
        Boolean = boolean;
        VerbatimEncoding = verbatimEncoding;
    }

    public RespType Type { get; }

    /// <summary>Raw payload bytes, excluding the type byte, any length header and the trailing CRLF.</summary>
    public ReadOnlySequence<byte> Payload { get; }

    /// <summary>Parsed value for <see cref="RespType.Integer"/>; otherwise 0.</summary>
    public long Integer { get; }

    /// <summary>Parsed value for <see cref="RespType.Boolean"/>; otherwise false.</summary>
    public bool Boolean { get; }

    /// <summary>
    /// The 3-byte encoding hint of a <see cref="RespType.VerbatimString"/> (e.g. <c>txt</c>,
    /// <c>mkd</c>), without the trailing colon. Empty for every other type.
    /// </summary>
    public ReadOnlySequence<byte> VerbatimEncoding { get; }
}
