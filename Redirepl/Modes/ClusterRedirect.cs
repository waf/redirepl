using System.Globalization;
using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Modes;

/// <summary>
/// <c>-c</c>: follow the <c>MOVED</c> and <c>ASK</c> redirects a cluster node replies with
/// (DESIGN.md §6).
/// </summary>
/// <remarks>
/// <para>
/// The catch with a streaming client is that a redirect <em>is</em> an error reply, and by the time
/// the renderer has seen it, it has already been printed. So in cluster mode top-level errors are
/// routed to a capturing visitor first — the same mechanism <c>-e</c> uses to divert an error to
/// stderr — and only replayed to the real renderer once they turn out not to be redirects. Errors
/// are single short frames, so buffering one costs nothing.
/// </para>
/// <para>
/// redis-cli loops on redirects without a bound. redirepl stops after <see cref="MaxHops"/> and says
/// so: two nodes that disagree about a slot would otherwise ping-pong the client forever, and a
/// cluster that needs more than a handful of hops for one key is broken in a way worth reporting
/// rather than hiding behind a hang.
/// </para>
/// </remarks>
internal static class ClusterRedirect
{
    /// <summary>Redirects followed for a single command before giving up.</summary>
    public const int MaxHops = 16;

    /// <summary>
    /// Runs a command, following redirects.
    /// </summary>
    /// <param name="reconnect">
    /// Opens a connection to a redirect target. The caller owns connection policy — the REPL also
    /// updates its prompt here — so this is its job rather than this helper's.
    /// </param>
    /// <param name="onRedirect">
    /// Reports a hop. Null outside interactive mode: redis-cli prints the redirect notice only at
    /// the prompt, so a script's stdout stays payload-only.
    /// </param>
    public static async Task<ClusterResult> ExecuteAsync(
        RespConnection connection,
        IReadOnlyList<CommandArg> args,
        Func<RespType, IRespVisitor> selectVisitor,
        Func<string, int, Task<RespConnection>> reconnect,
        Action<Redirect>? onRedirect,
        CancellationToken cancellationToken)
    {
        bool sendAsking = false;

        for (int hop = 0; ; hop++)
        {
            if (sendAsking)
            {
                RespValue asking = await connection
                    .ExecuteToValueAsync([CommandArg.Text("ASKING")], cancellationToken)
                    .ConfigureAwait(false);

                if (asking.IsError)
                {
                    throw new RedireplConnectionException($"ASKING was refused: {asking.Text}", null);
                }

                sendAsking = false;
            }

            var captured = new RespValueBuilder();
            RespType type = await connection
                .ExecuteAsync(args, t => t.IsError() ? captured : selectVisitor(t), cancellationToken)
                .ConfigureAwait(false);

            if (!type.IsError())
            {
                return new ClusterResult(connection, type);
            }

            if (!TryParse(captured.Result.Text, out Redirect redirect))
            {
                Replay(captured.Result, selectVisitor(type));
                return new ClusterResult(connection, type);
            }

            if (hop >= MaxHops)
            {
                throw new RedireplConnectionException(
                    $"Gave up after {MaxHops} cluster redirects; the last one pointed at " +
                    $"{redirect.Host}:{redirect.Port} for slot {redirect.Slot}.",
                    null);
            }

            onRedirect?.Invoke(redirect);

            await connection.DisposeAsync().ConfigureAwait(false);
            connection = await reconnect(redirect.Host, redirect.Port).ConfigureAwait(false);
            sendAsking = redirect.Ask;
        }
    }

    /// <summary>
    /// Parses <c>MOVED 3999 127.0.0.1:6381</c> or <c>ASK 3999 127.0.0.1:6381</c>.
    /// </summary>
    /// <remarks>
    /// The host is everything up to the <em>last</em> colon, so an unbracketed IPv6 address
    /// survives — the same split redis-cli makes.
    /// </remarks>
    public static bool TryParse(string error, out Redirect redirect)
    {
        redirect = default;

        bool ask = error.StartsWith("ASK ", StringComparison.Ordinal);
        if (!ask && !error.StartsWith("MOVED ", StringComparison.Ordinal))
        {
            return false;
        }

        string[] parts = error.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 ||
            !int.TryParse(parts[1], CultureInfo.InvariantCulture, out int slot))
        {
            return false;
        }

        string endpoint = parts[2].Trim();
        int colon = endpoint.LastIndexOf(':');
        if (colon <= 0 ||
            !int.TryParse(endpoint.AsSpan(colon + 1), CultureInfo.InvariantCulture, out int port))
        {
            return false;
        }

        redirect = new Redirect(ask, slot, endpoint[..colon], port);
        return true;
    }

    public static string Describe(Redirect redirect) =>
        $"-> Redirected to slot [{redirect.Slot}] located at {redirect.Host}:{redirect.Port}";

    /// <summary>Feeds a captured error to the renderer that should have received it.</summary>
    private static void Replay(RespValue error, IRespVisitor visitor)
    {
        visitor.OnReplyStart();
        visitor.OnScalar(new RespScalar(error.Type, new System.Buffers.ReadOnlySequence<byte>(error.Bytes)));
        visitor.OnReplyEnd();
    }
}

/// <summary>A parsed <c>MOVED</c>/<c>ASK</c> redirect.</summary>
internal readonly record struct Redirect(bool Ask, int Slot, string Host, int Port);

/// <summary>
/// The outcome of a possibly-redirected command: the connection it ended up on, which may not be
/// the one it started on, and the reply's top-level type.
/// </summary>
internal readonly record struct ClusterResult(RespConnection Connection, RespType Type);
