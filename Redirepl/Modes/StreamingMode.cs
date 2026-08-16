using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Modes;

/// <summary>
/// The commands that turn the connection into a one-way stream, and the loop that reads it
/// (DESIGN.md §8.3).
/// </summary>
/// <remarks>
/// <para>
/// <c>SUBSCRIBE</c> and friends and <c>MONITOR</c> never produce a single reply that ends the
/// command: the server keeps writing until the connection goes away. They therefore bypass the
/// request/response path entirely — the command is sent, and every frame that arrives afterwards
/// is rendered as it comes, until Ctrl+C.
/// </para>
/// <para>
/// Frames are read with <see cref="RespConnection.ReadFrameAsync"/> rather than
/// <c>ExecuteAsync</c>, because under RESP3 the subscribe confirmation is itself a <c>&gt;</c> push
/// frame: the normal path would route it to the push handler and then block forever waiting for a
/// reply that is never sent (DESIGN.md D2 — this is the modal RESP2 subscribe state, gone).
/// </para>
/// <para>
/// Blocking commands (<c>BLPOP</c>, <c>XREAD BLOCK</c>, <c>WAIT</c>, …) need nothing here. They do
/// send exactly one reply, so they simply wait in the ordinary path and are interruptible the same
/// way — which is why redirepl has no list of them to keep up to date.
/// </para>
/// </remarks>
public static class StreamingMode
{
    public static bool IsSubscribe(string commandName) =>
        Is(commandName, "SUBSCRIBE") || Is(commandName, "PSUBSCRIBE") || Is(commandName, "SSUBSCRIBE");

    public static bool IsMonitor(string commandName) => Is(commandName, "MONITOR");

    public static bool IsStreaming(string commandName) => IsSubscribe(commandName) || IsMonitor(commandName);

    /// <summary>
    /// Sends <paramref name="args"/> and renders every frame that follows until cancellation.
    /// </summary>
    /// <exception cref="OperationCanceledException">Always, on Ctrl+C — the loop has no other exit.</exception>
    public static async Task RunAsync(
        RespConnection connection,
        IReadOnlyList<CommandArg> args,
        IRespVisitor renderer,
        OutputSink sink,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(sink);

        await connection.SendCommandAsync(args, cancellationToken).ConfigureAwait(false);

        while (true)
        {
            await connection.ReadFrameAsync(renderer, cancellationToken).ConfigureAwait(false);

            // Flushed per frame: a subscriber that only sees output once the buffer fills is
            // useless, and messages arrive far apart.
            sink.Flush();
        }
    }

    private static bool Is(string commandName, string name) =>
        string.Equals(commandName, name, StringComparison.OrdinalIgnoreCase);
}
