using System.IO.Pipelines;
using System.Text;

namespace Redirepl.Protocol;

/// <summary>
/// One argument of an outbound command: either bytes already in memory, or a large payload
/// (e.g. <c>-x</c> stdin) that streams to the socket without ever being one contiguous array.
/// </summary>
public readonly struct CommandArg
{
    private readonly ReadOnlyMemory<byte> _bytes;
    private readonly IArgPayload? _payload;

    public CommandArg(ReadOnlyMemory<byte> bytes)
    {
        _bytes = bytes;
        _payload = null;
    }

    public CommandArg(IArgPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        _bytes = default;
        _payload = payload;
    }

    /// <summary>Length in bytes — always known up front, because RESP bulk strings are length-prefixed.</summary>
    public long Length => _payload?.Length ?? _bytes.Length;

    public bool IsPayload => _payload is not null;

    public ReadOnlyMemory<byte> Bytes => _bytes;

    public IArgPayload Payload => _payload ?? throw new InvalidOperationException("This argument is not a payload.");

    public static CommandArg Text(string value) => new(Encoding.UTF8.GetBytes(value));

    public static implicit operator CommandArg(ReadOnlyMemory<byte> bytes) => new(bytes);

    public static implicit operator CommandArg(byte[] bytes) => new(bytes);

    public override string ToString() => _payload is not null
        ? $"<{_payload.Length} byte payload>"
        : Encoding.UTF8.GetString(_bytes.Span);
}

/// <summary>A command argument whose bytes are produced on demand rather than held in one buffer.</summary>
public interface IArgPayload : IDisposable
{
    long Length { get; }

    /// <summary>
    /// Writes exactly <see cref="Length"/> bytes. Must be repeatable, because <c>-r</c> re-sends the
    /// same command.
    /// </summary>
    ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken);
}
