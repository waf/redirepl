namespace Redirepl.Protocol;

/// <summary>
/// The peer sent bytes that are not valid RESP3. Always fatal for the connection: a half-read
/// frame cannot be resynchronised, so the caller must reconnect (DESIGN.md §4.1).
/// </summary>
public sealed class RespProtocolException : Exception
{
    public RespProtocolException(string message) : base(message) { }
    public RespProtocolException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Could not establish or maintain a usable connection (DNS, TCP, TLS, HELLO, AUTH).</summary>
public sealed class RedireplConnectionException : Exception
{
    public RedireplConnectionException(string message) : base(message) { }
    public RedireplConnectionException(string message, Exception? inner) : base(message, inner) { }
}
