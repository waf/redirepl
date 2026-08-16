namespace Redirepl.Cli;

/// <summary>Process exit codes (DESIGN.md §6.1).</summary>
public static class ExitCodes
{
    public const int Ok = 0;

    /// <summary>A server error reply while <c>-e</c> is set, or any failure in non-interactive mode.</summary>
    public const int Error = 1;

    /// <summary>Bad command line.</summary>
    public const int Usage = 2;

    /// <summary>Could not connect, or the connection died.</summary>
    public const int ConnectionFailure = 3;
}
