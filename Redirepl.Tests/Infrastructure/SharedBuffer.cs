using System.Text;

namespace Redirepl.Tests.Infrastructure;

/// <summary>
/// An output stream a test can read while the code under test is still writing to it.
/// </summary>
/// <remarks>
/// The streaming modes only stop when the test cancels them, so the usual "run to completion, then
/// read the buffer" shape does not work: the test has to see the message before it can decide to
/// interrupt. A plain <see cref="MemoryStream"/> would be a data race.
/// </remarks>
public sealed class SharedBuffer : Stream
{
    private readonly Lock _gate = new();
    private readonly MemoryStream _inner = new();

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Everything written so far, decoded as UTF-8.</summary>
    public string Text
    {
        get
        {
            lock (_gate)
            {
                return Encoding.UTF8.GetString(_inner.ToArray());
            }
        }
    }

    /// <summary>Waits until <paramref name="expected"/> appears in the output.</summary>
    public async Task WaitForAsync(string expected, TimeSpan? timeout = null)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(15);
        DateTime deadline = DateTime.UtcNow + limit;

        while (DateTime.UtcNow < deadline)
        {
            if (Text.Contains(expected, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException(
            $"'{expected}' did not appear within {limit.TotalSeconds:0.#}s. Output so far:\n{Text}");
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        lock (_gate)
        {
            _inner.Write(buffer);
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Write(buffer.AsSpan(offset, count));
        return Task.CompletedTask;
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
