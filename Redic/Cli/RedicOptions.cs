using Redic.Codecs;
using Redic.Protocol;
using Redic.Rendering;

namespace Redic.Cli;

/// <summary>The resolved command line (DESIGN.md §6).</summary>
public sealed class RedicOptions
{
    public string Host { get; set; } = "127.0.0.1";

    public int Port { get; set; } = 6379;

    public string? UnixSocket { get; set; }

    public int Database { get; set; }

    public string? User { get; set; }

    public string? Password { get; set; }

    public bool NoAuthWarning { get; set; }

    public bool PasswordCameFromCommandLine { get; set; }

    public string? ClientName { get; set; }

    public bool UseTls { get; set; }

    public string? Sni { get; set; }

    public string? CaCertificateFile { get; set; }

    public string? CaCertificateDirectory { get; set; }

    public bool InsecureTls { get; set; }

    public string? ClientCertificateFile { get; set; }

    public string? ClientKeyFile { get; set; }

    public string? TlsCiphers { get; set; }

    public string? TlsCipherSuites { get; set; }

    public double ConnectTimeout { get; set; }

    /// <summary><c>-x</c>: read the last argument from stdin.</summary>
    public bool StdinLastArg { get; set; }

    /// <summary><c>-X &lt;tag&gt;</c>: replace the argument equal to this tag with stdin.</summary>
    public string? StdinTag { get; set; }

    /// <summary><c>-r</c>: repetitions; negative means forever.</summary>
    public long Repeat { get; set; } = 1;

    /// <summary><c>-i</c>: seconds between repetitions.</summary>
    public double Interval { get; set; }

    /// <summary>
    /// The format chosen by <c>--raw</c>/<c>--no-raw</c>/<c>--json</c>/<c>--quoted-json</c>/<c>--csv</c>;
    /// null means "raw unless stdout is a terminal".
    /// </summary>
    public OutputFormat? Format { get; set; }

    /// <summary><c>-d</c>: separator between elements of an aggregate reply in raw mode.</summary>
    public byte[] MultiBulkDelimiter { get; set; } = "\n"u8.ToArray();

    /// <summary><c>-D</c>: separator between whole replies in raw mode.</summary>
    public byte[] CommandDelimiter { get; set; } = "\n"u8.ToArray();

    /// <summary><c>-e</c>: exit non-zero when the server returns an error reply.</summary>
    public bool ExitOnError { get; set; }

    /// <summary>
    /// <c>--show-pushes</c>. Null means "yes when stdout is a terminal" — printing pushes into
    /// redirected output would corrupt the payload bytes.
    /// </summary>
    public bool? ShowPushes { get; set; }

    /// <summary><c>-o &lt;file&gt;</c>: redic extension — stream the reply payload to a file.</summary>
    public string? OutputFile { get; set; }

    /// <summary>
    /// <c>--decode &lt;chain&gt;</c>: redic extension — decode reply values through a codec chain.
    /// Null leaves payloads untouched.
    /// </summary>
    public CodecChain? Decode { get; set; }

    /// <summary>
    /// <c>--encode &lt;chain&gt;</c>: redic extension — transform the stdin argument before sending.
    /// Empty leaves it untouched.
    /// </summary>
    public IReadOnlyList<string> Encode { get; set; } = [];

    public string[] Command { get; set; } = [];

    /// <summary><c>--scan</c>: list keys with a <c>SCAN</c> loop instead of running a command.</summary>
    public bool Scan { get; set; }

    /// <summary><c>--stat</c>: print a line of server statistics every <c>-i</c> seconds.</summary>
    public bool Stat { get; set; }

    /// <summary>
    /// <c>--pattern</c>/<c>--quoted-pattern</c>: the <c>MATCH</c> pattern, as bytes so a
    /// non-UTF-8 glob still works. Null means no <c>MATCH</c> clause at all.
    /// </summary>
    public byte[]? ScanPattern { get; set; }

    /// <summary><c>--count</c>: the <c>COUNT</c> hint per <c>SCAN</c> call.</summary>
    public int ScanCount { get; set; } = 10;

    /// <summary>
    /// The format to render replies in. Raw is the default whenever the output is not a terminal,
    /// and <c>-o</c> always means "give me the exact bytes".
    /// </summary>
    public OutputFormat ResolveFormat() =>
        Format ?? (OutputFile is not null || Console.IsOutputRedirected ? OutputFormat.Raw : OutputFormat.Tty);

    public ConnectionOptions ToConnectionOptions() => new()
    {
        Host = Host,
        Port = Port,
        UnixSocket = UnixSocket,
        Database = Database,
        User = User,
        Password = Password,
        ClientName = ClientName,
        ConnectTimeout = ConnectTimeout,
        UseTls = UseTls,
        Sni = Sni,
        CaCertificateFile = CaCertificateFile,
        CaCertificateDirectory = CaCertificateDirectory,
        InsecureTls = InsecureTls,
        ClientCertificateFile = ClientCertificateFile,
        ClientKeyFile = ClientKeyFile,
        TlsCiphers = TlsCiphers,
        TlsCipherSuites = TlsCipherSuites,
    };
}
