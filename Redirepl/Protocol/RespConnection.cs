using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;

namespace Redirepl.Protocol;

/// <summary>
/// One RESP3 connection: request/response plus out-of-band pushes, with no multiplexing, so
/// blocking commands, MONITOR and SUBSCRIBE all work on the connection the user is holding
/// (DESIGN.md D1, §4.1).
/// </summary>
public sealed class RespConnection : IAsyncDisposable
{
    private readonly IRedireplTransport _transport;
    private readonly RespReader _reader;
    private readonly NullVisitor _discard = new();

    private RespConnection(IRedireplTransport transport, ConnectionOptions options)
    {
        _transport = transport;
        Options = options;
        _reader = new RespReader(transport.Input, options.StreamThreshold);
    }

    public ConnectionOptions Options { get; }

    /// <summary>The server's <c>HELLO 3</c> reply: server name, version, protocol, id, mode, role, modules.</summary>
    public RespValue Hello { get; private set; } = new() { Type = RespType.Null };

    public string ServerName { get; private set; } = "redis";

    public string ServerVersion { get; private set; } = "";

    /// <summary>Where out-of-band <c>&gt;</c> push frames are routed. Null discards them.</summary>
    public IRespVisitor? PushVisitor { get; set; }

    /// <summary>The database currently selected, tracked so a reconnect can restore it.</summary>
    public int Database { get; private set; }

    public static async Task<RespConnection> ConnectAsync(ConnectionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        Socket socket = await ConnectSocketAsync(options, cancellationToken).ConfigureAwait(false);

        IRedireplTransport transport;
        try
        {
            transport = options.UseTls
                ? await TlsDuplexPipe.CreateAsync(socket, options, cancellationToken).ConfigureAwait(false)
                : SocketDuplexPipe.Create(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        var connection = new RespConnection(transport, options);
        try
        {
            await connection.HandshakeAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<Socket> ConnectSocketAsync(ConnectionOptions options, CancellationToken cancellationToken)
    {
        System.Net.EndPoint endpoint = options.CreateEndPoint();
        var socket = options.UnixSocket is not null
            ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
            : new Socket(SocketType.Stream, ProtocolType.Tcp);

        if (options.UnixSocket is null)
        {
            socket.NoDelay = true;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (options.ConnectTimeout > 0)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(options.ConnectTimeout));
        }

        try
        {
            await socket.ConnectAsync(endpoint, timeout.Token).ConfigureAwait(false);
            return socket;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw new RedireplConnectionException(
                $"Could not connect to {options.Describe()}: timed out after {options.ConnectTimeout:0.##}s.",
                null);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            socket.Dispose();
            throw new RedireplConnectionException($"Could not connect to {options.Describe()}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// <c>HELLO 3</c> with AUTH folded in, then SELECT and CLIENT SETNAME. redirepl is RESP3-only, so
    /// a server that cannot speak it is a hard failure rather than a downgrade (DESIGN.md D2).
    /// </summary>
    private async Task HandshakeAsync(CancellationToken cancellationToken)
    {
        List<CommandArg> hello = [CommandArg.Text("HELLO"), CommandArg.Text("3")];
        if (Options.Password is not null)
        {
            hello.Add(CommandArg.Text("AUTH"));
            hello.Add(CommandArg.Text(Options.User ?? "default"));
            hello.Add(CommandArg.Text(Options.Password));
        }

        RespValue reply;
        try
        {
            reply = await ExecuteToValueAsync(hello, cancellationToken).ConfigureAwait(false);
        }
        catch (RespProtocolException ex)
        {
            throw new RedireplConnectionException(
                $"redirepl requires RESP3 (Redis 6.0+ / Valkey); {Options.Describe()} did not answer HELLO 3: {ex.Message}",
                ex);
        }

        if (reply.IsError)
        {
            string message = reply.Text;
            if (message.StartsWith("NOPROTO", StringComparison.Ordinal) ||
                message.Contains("unknown command", StringComparison.OrdinalIgnoreCase))
            {
                throw new RedireplConnectionException(
                    $"redirepl requires RESP3 (Redis 6.0+ / Valkey); server said: {message}",
                    null);
            }

            throw new RedireplConnectionException($"HELLO 3 failed: {message}", null);
        }

        Hello = reply;
        ServerName = reply["server"]?.Text ?? "redis";
        ServerVersion = reply["version"]?.Text ?? "";

        if (reply["proto"] is { } proto && proto.Integer != 3)
        {
            throw new RedireplConnectionException(
                $"redirepl requires RESP3 but the server negotiated protocol {proto.Integer}.",
                null);
        }

        if (Options.Database != 0)
        {
            await SelectAsync(Options.Database, cancellationToken).ConfigureAwait(false);
        }

        if (Options.ClientName is not null)
        {
            RespValue setName = await ExecuteToValueAsync(
                [CommandArg.Text("CLIENT"), CommandArg.Text("SETNAME"), CommandArg.Text(Options.ClientName)],
                cancellationToken).ConfigureAwait(false);
            if (setName.IsError)
            {
                throw new RedireplConnectionException($"CLIENT SETNAME failed: {setName.Text}", null);
            }
        }
    }

    public async Task SelectAsync(int database, CancellationToken cancellationToken)
    {
        RespValue reply = await ExecuteToValueAsync(
            [CommandArg.Text("SELECT"), CommandArg.Text(database.ToString())],
            cancellationToken).ConfigureAwait(false);
        if (reply.IsError)
        {
            throw new RedireplConnectionException($"SELECT {database} failed: {reply.Text}", null);
        }

        Database = database;
    }

    /// <summary>
    /// Sends a command and streams its reply into <paramref name="visitor"/>.
    /// </summary>
    /// <returns>The reply's top-level type, so callers can detect errors for <c>-e</c>.</returns>
    public ValueTask<RespType> ExecuteAsync(
        IReadOnlyList<CommandArg> args,
        IRespVisitor visitor,
        CancellationToken cancellationToken)
        => ExecuteAsync(args, _ => visitor, cancellationToken);

    /// <summary>
    /// Sends a command and streams its reply into the visitor chosen by
    /// <paramref name="selectVisitor"/>, which is called with the reply's type before any of it is
    /// rendered. That is what lets <c>-e</c> divert a top-level error to stderr while leaving
    /// stdout empty.
    /// </summary>
    public async ValueTask<RespType> ExecuteAsync(
        IReadOnlyList<CommandArg> args,
        Func<RespType, IRespVisitor> selectVisitor,
        CancellationToken cancellationToken)
    {
        await SendAsync(args, cancellationToken).ConfigureAwait(false);
        return await ReadReplyAsync(selectVisitor, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads one reply, dispatching any out-of-band pushes that precede it.</summary>
    public ValueTask<RespType> ReadReplyAsync(IRespVisitor visitor, CancellationToken cancellationToken)
        => ReadReplyAsync(_ => visitor, cancellationToken);

    /// <summary>
    /// Sends a command without reading anything back, for the streaming modes (DESIGN.md §8.3).
    /// </summary>
    public ValueTask SendCommandAsync(IReadOnlyList<CommandArg> args, CancellationToken cancellationToken)
        => SendAsync(args, cancellationToken);

    /// <summary>
    /// Reads the next frame of any kind — reply or <c>&gt;</c> push — into
    /// <paramref name="visitor"/>, with no push routing.
    /// </summary>
    /// <remarks>
    /// This is what SUBSCRIBE and MONITOR modes read with: there every frame <em>is</em> the
    /// output, so routing pushes elsewhere would hide the messages the user asked for.
    /// </remarks>
    public ValueTask<RespType> ReadFrameAsync(IRespVisitor visitor, CancellationToken cancellationToken)
        => _reader.ReadReplyAsync(visitor, cancellationToken);

    /// <summary>
    /// Renders any push frames that have already arrived, without waiting for the network
    /// (DESIGN.md §8.3).
    /// </summary>
    /// <remarks>
    /// Called before the REPL draws a prompt, so an invalidation or pub/sub message that turned up
    /// while the user was thinking is printed then rather than surfacing later, in front of an
    /// unrelated command's reply. It only ever blocks on a frame that is already partly buffered,
    /// which by definition is mid-flight and completes immediately.
    /// </remarks>
    public async ValueTask DrainPushesAsync(CancellationToken cancellationToken)
    {
        while (_reader.TryPeekType(out RespType type) && type == RespType.Push)
        {
            await _reader.ReadReplyAsync(PushVisitor ?? _discard, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reads one reply, dispatching any out-of-band pushes that precede it.</summary>
    public async ValueTask<RespType> ReadReplyAsync(
        Func<RespType, IRespVisitor> selectVisitor,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            RespType next = await _reader.PeekTypeAsync(cancellationToken).ConfigureAwait(false);
            if (next != RespType.Push)
            {
                return await _reader
                    .ReadReplyAsync(selectVisitor(next), cancellationToken)
                    .ConfigureAwait(false);
            }

            await _reader.ReadReplyAsync(PushVisitor ?? _discard, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask<RespValue> ExecuteToValueAsync(
        IReadOnlyList<CommandArg> args,
        CancellationToken cancellationToken)
    {
        var builder = new RespValueBuilder();
        await ExecuteAsync(args, builder, cancellationToken).ConfigureAwait(false);
        return builder.Result;
    }

    private async ValueTask SendAsync(IReadOnlyList<CommandArg> args, CancellationToken cancellationToken)
    {
        if (args.Count == 0)
        {
            throw new ArgumentException("A command needs at least one argument.", nameof(args));
        }

        PipeWriter writer = _transport.Output;
        RespWriter.WriteArrayHeader(writer, args.Count);

        foreach (CommandArg arg in args)
        {
            if (arg.IsPayload)
            {
                RespWriter.WriteBulkHeader(writer, arg.Length);
                await arg.Payload.WriteToAsync(writer, cancellationToken).ConfigureAwait(false);
                RespWriter.WriteCrlf(writer);
            }
            else
            {
                RespWriter.WriteBulkString(writer, arg.Bytes.Span);
            }
        }

        FlushResult flush = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (flush.IsCompleted)
        {
            throw new RedireplConnectionException(
                $"The connection to {Options.Describe()} was closed while sending a command.",
                null);
        }
    }

    /// <summary>Formats the <c>HELLO</c> reply the way redis-cli's startup banner does.</summary>
    public string DescribeServer()
    {
        var text = new StringBuilder(ServerName);
        if (ServerVersion.Length > 0)
        {
            text.Append(' ').Append(ServerVersion);
        }

        return text.ToString();
    }

    public ValueTask DisposeAsync() => _transport.DisposeAsync();

    /// <summary>Consumes a reply and throws it away — used for pushes when <c>--show-pushes no</c>.</summary>
    private sealed class NullVisitor : IRespVisitor
    {
        public void OnReplyStart()
        {
        }

        public void OnReplyEnd()
        {
        }

        public void OnScalar(in RespScalar value)
        {
        }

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
            while (true)
            {
                ReadResult result = await body.ReadAsync(cancellationToken).ConfigureAwait(false);
                body.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted)
                {
                    return;
                }
            }
        }
    }
}
