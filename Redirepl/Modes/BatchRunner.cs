using System.Text;
using Redirepl.Cli;
using Redirepl.Rendering;
using Redirepl.Repl;

namespace Redirepl.Modes;

/// <summary>
/// Reads newline-separated commands from stdin when redirepl is started without one and stdin is not
/// a terminal (DESIGN.md §6).
/// </summary>
/// <remarks>
/// <para>
/// This is the same session the interactive prompt drives, only with the line source swapped: the
/// redis-cli quoting rules, the repeat prefix, the client-side commands and the codec suffixes all
/// work in a script exactly as they do at the prompt.
/// </para>
/// <para>
/// Following redis-cli, a server error does not stop the script and does not change the exit code,
/// even with <c>-e</c> — that flag governs the one-shot path, where a single command's outcome
/// <em>is</em> the program's outcome.
/// </para>
/// <para>
/// Input is decoded as UTF-8. Bytes that are not valid UTF-8 have to be written with the
/// <c>\xHH</c> escapes the tokenizer already understands; that is the same constraint the
/// interactive prompt has, since a terminal hands over text too.
/// </para>
/// </remarks>
internal static class BatchRunner
{
    public static async Task<int> RunAsync(RedireplOptions options, CancellationToken cancellationToken)
    {
        using OutputSink sink = OutputTarget.CreateSink(options);
        OutputFormat format = options.ResolveFormat();

        await using var session = new ReplSession(options, sink, OutputTarget.UseColors(format), format);
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));

        while (await input.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!await session.ExecuteLineAsync(line, cancellationToken).ConfigureAwait(false))
            {
                break;
            }

            await session.FlushPendingPushesAsync(cancellationToken).ConfigureAwait(false);
        }

        sink.Flush();
        return ExitCodes.Ok;
    }
}
