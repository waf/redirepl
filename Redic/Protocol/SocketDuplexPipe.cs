using System.IO.Pipelines;
using System.Net.Sockets;

namespace Redic.Protocol;

/// <summary>
/// A socket exposed directly as an <see cref="IDuplexPipe"/> — no <see cref="NetworkStream"/> in
/// the path (DESIGN.md §4.1). Two pump loops move bytes between the socket and a pair of
/// <see cref="Pipe"/>s, which gives backpressure in both directions.
/// </summary>
public sealed class SocketDuplexPipe : IDuplexPipe, IAsyncDisposable
{
    private const int ReceiveBufferHint = 64 * 1024;

    private readonly Socket _socket;
    private readonly Pipe _receivePipe;
    private readonly Pipe _sendPipe;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _pumps;
    private int _disposed;

    private SocketDuplexPipe(Socket socket)
    {
        _socket = socket;
        _receivePipe = new Pipe(new PipeOptions(useSynchronizationContext: false));
        _sendPipe = new Pipe(new PipeOptions(useSynchronizationContext: false));
        _pumps = Task.WhenAll(ReceivePumpAsync(), SendPumpAsync());
    }

    public PipeReader Input => _receivePipe.Reader;

    public PipeWriter Output => _sendPipe.Writer;

    public static SocketDuplexPipe Create(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return new SocketDuplexPipe(socket);
    }

    private async Task ReceivePumpAsync()
    {
        Exception? failure = null;
        try
        {
            while (true)
            {
                Memory<byte> buffer = _receivePipe.Writer.GetMemory(ReceiveBufferHint);
                int received = await _socket
                    .ReceiveAsync(buffer, SocketFlags.None, _shutdown.Token)
                    .ConfigureAwait(false);
                if (received == 0)
                {
                    break;
                }

                _receivePipe.Writer.Advance(received);
                FlushResult flush = await _receivePipe.Writer.FlushAsync(_shutdown.Token).ConfigureAwait(false);
                if (flush.IsCompleted || flush.IsCanceled)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        await _receivePipe.Writer.CompleteAsync(failure).ConfigureAwait(false);
    }

    private async Task SendPumpAsync()
    {
        Exception? failure = null;
        try
        {
            while (true)
            {
                ReadResult result = await _sendPipe.Reader.ReadAsync(_shutdown.Token).ConfigureAwait(false);
                if (result.IsCanceled)
                {
                    break;
                }

                foreach (ReadOnlyMemory<byte> segment in result.Buffer)
                {
                    ReadOnlyMemory<byte> remaining = segment;
                    while (!remaining.IsEmpty)
                    {
                        int sent = await _socket
                            .SendAsync(remaining, SocketFlags.None, _shutdown.Token)
                            .ConfigureAwait(false);
                        remaining = remaining[sent..];
                    }
                }

                _sendPipe.Reader.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        await _sendPipe.Reader.CompleteAsync(failure).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _sendPipe.Writer.CompleteAsync().ConfigureAwait(false);
        await _receivePipe.Reader.CompleteAsync().ConfigureAwait(false);
        await _shutdown.CancelAsync().ConfigureAwait(false);

        try
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException)
        {
            // Already gone.
        }
        catch (ObjectDisposedException)
        {
            // Already gone.
        }

        _socket.Dispose();

        try
        {
            await _pumps.ConfigureAwait(false);
        }
        catch
        {
            // Pump failures during teardown are expected and uninteresting.
        }

        _shutdown.Dispose();
    }
}
