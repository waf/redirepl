using System.IO.Pipelines;

namespace Redirepl.Protocol;

/// <summary>
/// The transport boundary: everything above it sees only <see cref="PipeReader"/> and
/// <see cref="PipeWriter"/>, never a <see cref="Stream"/> (DESIGN.md §4.1).
/// </summary>
/// <remarks>
/// There are two implementations — <see cref="SocketDuplexPipe"/> for plaintext, which is pipes all
/// the way down, and <see cref="TlsDuplexPipe"/>, which has to sandwich an
/// <c>SslStream</c> because .NET has no pipe-native TLS. The protocol layer cannot tell them apart.
/// </remarks>
public interface IRedireplTransport : IDuplexPipe, IAsyncDisposable
{
}
