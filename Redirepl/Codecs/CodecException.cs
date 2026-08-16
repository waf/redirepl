namespace Redirepl.Codecs;

/// <summary>
/// An encode chain could not be applied to the input.
/// </summary>
/// <remarks>
/// Fatal, unlike a decode failure: a decode failure only affects how a reply is displayed, but
/// storing a value the user did not ask for is worse than refusing to store anything
/// (DESIGN.md §9.4).
/// </remarks>
public sealed class CodecException : Exception
{
    public CodecException(string message) : base(message) { }

    public CodecException(string message, Exception? inner) : base(message, inner) { }
}
