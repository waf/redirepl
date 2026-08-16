using System.Buffers;
using System.IO.Pipelines;

namespace Redirepl.Protocol;

/// <summary>
/// Buffers an input stream so its exact length is known before the bulk header is written, without
/// ever materialising one giant array: pooled chunks up to <see cref="SpillThreshold"/>, then a
/// temp file (DESIGN.md §9.4).
/// </summary>
public sealed class SpooledPayload : IArgPayload
{
    /// <summary>Above this many buffered bytes the payload spills to a temp file. 64 MiB, per DESIGN.md §9.4.</summary>
    public const long SpillThreshold = 64L * 1024 * 1024;

    private const int ChunkSize = 1024 * 1024;

    private readonly List<byte[]> _chunks = [];
    private int _lastChunkLength;
    private FileStream? _spillFile;
    private bool _disposed;

    private SpooledPayload()
    {
    }

    public long Length { get; private set; }

    /// <summary>True when the payload outgrew <see cref="SpillThreshold"/> and lives on disk.</summary>
    public bool Spilled => _spillFile is not null;

    public static async ValueTask<SpooledPayload> CreateAsync(Stream source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var payload = new SpooledPayload();
        try
        {
            await payload.FillAsync(source, cancellationToken).ConfigureAwait(false);
            return payload;
        }
        catch
        {
            payload.Dispose();
            throw;
        }
    }

    private async ValueTask FillAsync(Stream source, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_spillFile is not null)
            {
                await source.CopyToAsync(_spillFile, ChunkSize, cancellationToken).ConfigureAwait(false);
                Length = _spillFile.Length;
                await _spillFile.FlushAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            if (_chunks.Count == 0 || _lastChunkLength == ChunkSize)
            {
                _chunks.Add(ArrayPool<byte>.Shared.Rent(ChunkSize));
                _lastChunkLength = 0;
            }

            byte[] chunk = _chunks[^1];
            int read = await source
                .ReadAsync(chunk.AsMemory(_lastChunkLength, ChunkSize - _lastChunkLength), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            _lastChunkLength += read;
            Length += read;

            if (Length > SpillThreshold)
            {
                await SpillAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask SpillAsync(CancellationToken cancellationToken)
    {
        _spillFile = new FileStream(
            Path.Combine(Path.GetTempPath(), $"redirepl-{Guid.NewGuid():N}.tmp"),
            new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
                BufferSize = ChunkSize,
            });

        for (int i = 0; i < _chunks.Count; i++)
        {
            int length = i == _chunks.Count - 1 ? _lastChunkLength : ChunkSize;
            await _spillFile.WriteAsync(_chunks[i].AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }

        ReleaseChunks();
    }

    public async ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_spillFile is not null)
        {
            _spillFile.Position = 0;
            await _spillFile.CopyToAsync(writer, cancellationToken).ConfigureAwait(false);
            return;
        }

        for (int i = 0; i < _chunks.Count; i++)
        {
            int length = i == _chunks.Count - 1 ? _lastChunkLength : ChunkSize;
            RespWriter.WriteRaw(writer, _chunks[i].AsSpan(0, length));

            // Flush per chunk so a huge payload respects socket backpressure instead of piling up
            // in the pipe.
            FlushResult flush = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (flush.IsCompleted)
            {
                throw new RedireplConnectionException("The connection was closed while sending an argument.", null);
            }
        }
    }

    private void ReleaseChunks()
    {
        foreach (byte[] chunk in _chunks)
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        _chunks.Clear();
        _lastChunkLength = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseChunks();
        _spillFile?.Dispose();
        _spillFile = null;
    }
}
