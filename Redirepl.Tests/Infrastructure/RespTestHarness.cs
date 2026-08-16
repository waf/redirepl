using System.IO.Pipelines;
using System.Text;
using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Tests.Infrastructure;

/// <summary>
/// Drives <see cref="RespReader"/> over canned wire bytes, so the exotic frames the live server
/// cannot produce on demand (big numbers, booleans, attributes, pushes) are still covered.
/// </summary>
public static class RespTestHarness
{
    /// <summary>Converts a readable wire spec, using <c>\r\n</c> escapes, into bytes.</summary>
    public static byte[] Wire(string spec) => Encoding.UTF8.GetBytes(spec.Replace("\\r\\n", "\r\n"));

    /// <summary>
    /// Reads <paramref name="replies"/> replies from <paramref name="wire"/> and returns everything
    /// the renderer wrote.
    /// </summary>
    /// <param name="chunkSize">
    /// When positive, the bytes are delivered in chunks of this size, which exercises the reader's
    /// resumable parsing across network reads.
    /// </param>
    public static async Task<byte[]> RenderAsync(
        byte[] wire,
        Func<OutputSink, IRespVisitor> createRenderer,
        int replies = 1,
        int chunkSize = 0,
        long streamThreshold = RespReader.DefaultStreamThreshold)
    {
        var pipe = new Pipe();
        Task feed = FeedAsync(pipe.Writer, wire, chunkSize);

        var output = new MemoryStream();
        using (var sink = new OutputSink(output))
        {
            var reader = new RespReader(pipe.Reader, streamThreshold);
            IRespVisitor renderer = createRenderer(sink);
            for (int i = 0; i < replies; i++)
            {
                await reader.ReadReplyAsync(renderer, CancellationToken.None);
            }

            sink.Flush();
        }

        await feed;
        return output.ToArray();
    }

    /// <summary>Reads one reply and returns it as a materialised tree.</summary>
    public static async Task<RespValue> ReadValueAsync(
        byte[] wire,
        int chunkSize = 0,
        long streamThreshold = RespReader.DefaultStreamThreshold)
    {
        var pipe = new Pipe();
        Task feed = FeedAsync(pipe.Writer, wire, chunkSize);

        var reader = new RespReader(pipe.Reader, streamThreshold);
        var builder = new RespValueBuilder();
        await reader.ReadReplyAsync(builder, CancellationToken.None);

        await feed;
        return builder.Result;
    }

    /// <summary>Reads one reply and returns its top-level type, discarding the payload.</summary>
    public static async Task<RespType> ReadTypeAsync(byte[] wire, int chunkSize = 0)
    {
        var pipe = new Pipe();
        Task feed = FeedAsync(pipe.Writer, wire, chunkSize);

        var reader = new RespReader(pipe.Reader);
        RespType type = await reader.ReadReplyAsync(new RespValueBuilder(), CancellationToken.None);

        await feed;
        return type;
    }

    public static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private static async Task FeedAsync(PipeWriter writer, byte[] wire, int chunkSize)
    {
        try
        {
            if (chunkSize <= 0)
            {
                await writer.WriteAsync(wire);
            }
            else
            {
                for (int offset = 0; offset < wire.Length; offset += chunkSize)
                {
                    int take = Math.Min(chunkSize, wire.Length - offset);
                    await writer.WriteAsync(wire.AsMemory(offset, take));
                    await Task.Yield();
                }
            }
        }
        finally
        {
            await writer.CompleteAsync();
        }
    }
}
