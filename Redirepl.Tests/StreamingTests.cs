using System.IO.Pipelines;
using System.Security.Cryptography;
using Redirepl.Protocol;
using Redirepl.Tests.Infrastructure;

namespace Redirepl.Tests;

/// <summary>
/// The performance claim that motivates owning the protocol layer: a huge value must render or copy
/// with memory proportional to a pipe segment, not to the value (DESIGN.md §4.2, §10, §12).
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class StreamingTests(RedisFixture redis)
{
    private const int HugeValueSize = 100 * 1024 * 1024;

    /// <summary>
    /// Headroom over the design's 16 MB target. The reply itself is never buffered; this budget
    /// covers pipe segments, the socket pumps and test scaffolding.
    /// </summary>
    private const long AllocationBudget = 16 * 1024 * 1024;

    [RedisFact]
    public async Task A_100mb_value_round_trips_intact()
    {
        string key = redis.Key("huge");
        byte[] expectedHash = await SetHugeValueAsync(key);

        var hasher = new HashingVisitor();
        await redis.Connection.ExecuteAsync(
            [CommandArg.Text("GET"), CommandArg.Text(key)],
            hasher,
            CancellationToken.None);

        Assert.Equal(HugeValueSize, hasher.TotalBytes);
        Assert.Equal(Convert.ToHexString(expectedHash), Convert.ToHexString(hasher.Hash));
    }

    [RedisFact]
    public async Task Reading_a_100mb_value_does_not_allocate_in_proportion_to_it()
    {
        string key = redis.Key("huge-alloc");
        await SetHugeValueAsync(key);

        // Warm up so first-call JIT and pooled buffers are not charged to the measurement.
        await ReadAndDiscardAsync(key);

        long before = GC.GetTotalAllocatedBytes(precise: true);
        await ReadAndDiscardAsync(key);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.True(
            allocated < AllocationBudget,
            $"Reading a {HugeValueSize / (1024 * 1024)} MB value allocated {allocated:N0} bytes, " +
            $"which exceeds the {AllocationBudget:N0} byte budget.");
    }

    [RedisFact]
    public async Task A_streamed_body_is_delivered_as_a_bounded_reader_not_a_buffer()
    {
        string key = redis.Key("huge-shape");
        await SetHugeValueAsync(key);

        var hasher = new HashingVisitor();
        await redis.Connection.ExecuteAsync(
            [CommandArg.Text("GET"), CommandArg.Text(key)],
            hasher,
            CancellationToken.None);

        Assert.True(hasher.SawStreamedBody, "A 100 MB value should stream, not buffer.");
        Assert.True(
            hasher.LargestSegment < 8 * 1024 * 1024,
            $"Largest pipe segment was {hasher.LargestSegment:N0} bytes; the body should arrive in small chunks.");
    }

    [RedisTheory]
    [InlineData(96 * 1024)]
    [InlineData(512 * 1024)]
    [InlineData((1024 * 1024) - 1)]
    public async Task Values_between_the_pipe_buffer_and_the_stream_threshold_round_trip(int size)
    {
        // These are buffered, not streamed, so the reader has to hold the whole payload before
        // handing it over. That only works if the transport lets more than one segment accumulate.
        string key = redis.Key($"midsize-{size}");
        byte[] payload = new byte[size];
        Random.Shared.NextBytes(payload);

        await redis.Connection.ExecuteToValueAsync(
            [CommandArg.Text("SET"), CommandArg.Text(key), new CommandArg(payload)],
            CancellationToken.None);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var hasher = new HashingVisitor();
        await redis.Connection.ExecuteAsync(
            [CommandArg.Text("GET"), CommandArg.Text(key)],
            hasher,
            timeout.Token);

        Assert.False(hasher.SawStreamedBody, "A value under the threshold should be buffered.");
        Assert.Equal(size, hasher.TotalBytes);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(payload)),
            Convert.ToHexString(hasher.Hash));
    }

    [RedisFact]
    public async Task Small_values_stay_on_the_buffered_path()
    {
        string key = redis.Key("small");
        await redis.ExecuteAsync("SET", key, new string('x', 1024));

        var hasher = new HashingVisitor();
        await redis.Connection.ExecuteAsync(
            [CommandArg.Text("GET"), CommandArg.Text(key)],
            hasher,
            CancellationToken.None);

        Assert.False(hasher.SawStreamedBody);
        Assert.Equal(1024, hasher.TotalBytes);
    }

    [Fact]
    public async Task A_payload_larger_than_the_spill_threshold_moves_to_disk()
    {
        var source = new MemoryStream(new byte[SpooledPayload.SpillThreshold + (1024 * 1024)]);

        using SpooledPayload payload = await SpooledPayload.CreateAsync(source, CancellationToken.None);

        Assert.True(payload.Spilled);
        Assert.Equal(source.Length, payload.Length);
    }

    [Fact]
    public async Task A_small_payload_stays_in_memory_and_can_be_written_twice()
    {
        byte[] content = "hello payload"u8.ToArray();
        using SpooledPayload payload = await SpooledPayload.CreateAsync(
            new MemoryStream(content), CancellationToken.None);

        Assert.False(payload.Spilled);
        Assert.Equal(content.Length, payload.Length);

        // -r re-sends the same command, so a payload must be replayable.
        Assert.Equal(content, await WriteToArrayAsync(payload));
        Assert.Equal(content, await WriteToArrayAsync(payload));
    }

    private static async Task<byte[]> WriteToArrayAsync(SpooledPayload payload)
    {
        var pipe = new Pipe();
        await payload.WriteToAsync(pipe.Writer, CancellationToken.None);
        await pipe.Writer.CompleteAsync();

        var output = new MemoryStream();
        await pipe.Reader.CopyToAsync(output);
        return output.ToArray();
    }

    private async Task<byte[]> SetHugeValueAsync(string key)
    {
        byte[] block = new byte[1024 * 1024];
        Random.Shared.NextBytes(block);

        var source = new RepeatingStream(block, HugeValueSize);
        using SpooledPayload payload = await SpooledPayload.CreateAsync(source, CancellationToken.None);

        RespValue reply = await redis.Connection.ExecuteToValueAsync(
            [CommandArg.Text("SET"), CommandArg.Text(key), new CommandArg(payload)],
            CancellationToken.None);
        Assert.False(reply.IsError, reply.Text);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long written = 0; written < HugeValueSize; written += block.Length)
        {
            hash.AppendData(block, 0, (int)Math.Min(block.Length, HugeValueSize - written));
        }

        return hash.GetHashAndReset();
    }

    private async Task ReadAndDiscardAsync(string key)
    {
        await redis.Connection.ExecuteAsync(
            [CommandArg.Text("GET"), CommandArg.Text(key)],
            new DiscardingVisitor(),
            CancellationToken.None);
    }

    /// <summary>Produces <paramref name="total"/> bytes by repeating a block, without holding them all.</summary>
    private sealed class RepeatingStream(byte[] block, long total) : Stream
    {
        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => total;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long remaining = total - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            int take = (int)Math.Min(Math.Min(buffer.Length, remaining), block.Length - (_position % block.Length));
            block.AsSpan((int)(_position % block.Length), take).CopyTo(buffer);
            _position += take;
            return take;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private class DiscardingVisitor : IRespVisitor
    {
        public bool SawStreamedBody { get; private set; }

        public long TotalBytes { get; private set; }

        public long LargestSegment { get; private set; }

        public void OnReplyStart()
        {
        }

        public void OnReplyEnd()
        {
        }

        public virtual void OnScalar(in RespScalar value) => TotalBytes += value.Payload.Length;

        public void OnAggregateStart(RespType type, long count)
        {
        }

        public void OnAggregateEnd(RespType type)
        {
        }

        public async ValueTask OnStreamedStringAsync(
            RespType type,
            long length,
            ReadOnlyMemory<byte> verbatimEncoding,
            PipeReader body,
            CancellationToken cancellationToken)
        {
            SawStreamedBody = true;
            while (true)
            {
                ReadResult result = await body.ReadAsync(cancellationToken);
                LargestSegment = Math.Max(LargestSegment, result.Buffer.Length);
                TotalBytes += result.Buffer.Length;
                Consume(result.Buffer);
                body.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted)
                {
                    return;
                }
            }
        }

        protected virtual void Consume(in System.Buffers.ReadOnlySequence<byte> buffer)
        {
        }
    }

    private sealed class HashingVisitor : DiscardingVisitor
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public byte[] Hash => _hash.GetCurrentHash();

        public override void OnScalar(in RespScalar value)
        {
            base.OnScalar(value);
            foreach (ReadOnlyMemory<byte> segment in value.Payload)
            {
                _hash.AppendData(segment.Span);
            }
        }

        protected override void Consume(in System.Buffers.ReadOnlySequence<byte> buffer)
        {
            foreach (ReadOnlyMemory<byte> segment in buffer)
            {
                _hash.AppendData(segment.Span);
            }
        }
    }
}
