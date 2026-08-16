using System.Buffers;
using System.IO.Pipelines;
using Redirepl.Protocol;

namespace Redirepl.Codecs;

/// <summary>
/// Applies an encode chain to the value supplied on stdin before it is sent (DESIGN.md §9.4).
/// </summary>
/// <remarks>
/// <para>
/// Encode chains run left to right and have no terminal formatter: <c>json,gzip</c> means
/// "validate and minify, then gzip". That is a different grammar from a decode chain, where the
/// formatter is a terminal presenter and must come last.
/// </para>
/// <para>
/// Unlike a decode failure, which is only a display concern, an encode failure is fatal — storing
/// a value the user did not ask for would be worse than refusing.
/// </para>
/// </remarks>
public static class CodecEncoder
{
    /// <summary>Parses an encode chain: transforms and <c>json</c>, in application order.</summary>
    public static bool TryParseChain(string spec, out IReadOnlyList<string> steps, out string error)
    {
        steps = [];
        error = "";

        string[] parts = spec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            error = "Empty codec chain.";
            return false;
        }

        var parsed = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            string name = part.ToLowerInvariant();

            if (name == "json" || CodecRegistry.Find(name) is not null)
            {
                parsed.Add(name);
                continue;
            }

            error = name is "auto" or "utf8" or "raw"
                ? $"'{name}' has no meaning when encoding; use transforms or json."
                : $"Unknown codec '{name}'. Known: {string.Join(", ", CodecRegistry.TransformNames)}, json.";
            return false;
        }

        steps = parsed;
        return true;
    }

    /// <summary>
    /// Runs <paramref name="steps"/> over <paramref name="source"/> and returns the encoded bytes
    /// as a command argument.
    /// </summary>
    /// <remarks>
    /// The result is spooled to a temp file rather than held in memory: RESP bulk strings are
    /// length-prefixed, so the encoded body must be complete before the header can be written, and
    /// <c>-x</c> is routinely used with very large values.
    /// </remarks>
    public static async Task<IArgPayload> EncodeAsync(
        IReadOnlyList<string> steps,
        Stream source,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(source);

        Stream input = source;
        Stream? minified = null;

        try
        {
            // JSON is not a stream transform, so it is applied as a buffered step wherever it
            // appears in the chain.
            if (steps.Contains("json"))
            {
                minified = await MinifyAsync(input, cancellationToken).ConfigureAwait(false);
                input = minified;
            }

            var spool = new TempFilePayload();
            try
            {
                Stream destination = spool.Stream;

                // The last transform sits closest to the destination, so writing into the
                // outermost wrapper applies the steps in order.
                var wrappers = new List<Stream>();
                Stream current = destination;
                for (int i = steps.Count - 1; i >= 0; i--)
                {
                    if (steps[i] == "json")
                    {
                        continue;
                    }

                    current = CodecRegistry.Find(steps[i])!.Wrap(current, CodecDirection.Encode);
                    wrappers.Add(current);
                }

                try
                {
                    await input.CopyToAsync(current, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or CodecException))
                {
                    throw new CodecException($"could not encode the input: {ex.Message.TrimEnd('.', ' ')}", ex);
                }

                // Dispose outermost first: compression formats only emit their trailer on close.
                for (int i = wrappers.Count - 1; i >= 0; i--)
                {
                    await wrappers[i].DisposeAsync().ConfigureAwait(false);
                }

                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                return spool;
            }
            catch
            {
                spool.Dispose();
                throw;
            }
        }
        finally
        {
            if (minified is not null)
            {
                await minified.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<Stream> MinifyAsync(Stream source, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);

        var output = new ArrayBufferWriter<byte>((int)Math.Max(256, buffer.Length));
        if (!JsonFormatter.TryFormat(
                new ReadOnlySequence<byte>(buffer.GetBuffer().AsMemory(0, (int)buffer.Length)),
                output,
                out string error,
                indented: false))
        {
            throw new CodecException($"input is not valid JSON: {error}");
        }

        return new MemoryStream(output.WrittenSpan.ToArray(), writable: false);
    }

    /// <summary>A command argument backed by a temp file that deletes itself on close.</summary>
    private sealed class TempFilePayload : IArgPayload
    {
        private readonly FileStream _file = new(
            Path.Combine(Path.GetTempPath(), $"redirepl-encode-{Guid.NewGuid():N}.tmp"),
            new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
                BufferSize = 1024 * 1024,
            });

        public Stream Stream => _file;

        public long Length => _file.Length;

        public async ValueTask WriteToAsync(PipeWriter writer, CancellationToken cancellationToken)
        {
            _file.Position = 0;
            await _file.CopyToAsync(writer, cancellationToken).ConfigureAwait(false);
        }

        public void Dispose() => _file.Dispose();
    }
}
