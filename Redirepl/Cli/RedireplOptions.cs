using Redirepl.Codecs;
using Redirepl.Protocol;
using Redirepl.Rendering;

namespace Redirepl.Cli;

/// <summary>
/// The special modes that replace running a command (DESIGN.md §6). Mutually exclusive.
/// </summary>
public enum RedireplMode
{
    /// <summary>Run the command given on the line, or start the REPL / read a script.</summary>
    Command,

    /// <summary><c>--scan</c></summary>
    Scan,

    /// <summary><c>--stat</c></summary>
    Stat,

    /// <summary><c>--latency</c>, or <c>--latency-history</c> which implies it.</summary>
    Latency,

    /// <summary><c>--latency-dist</c></summary>
    LatencyDist,

    /// <summary><c>--bigkeys</c></summary>
    BigKeys,

    /// <summary><c>--memkeys</c>, or <c>--memkeys-samples</c> which implies it.</summary>
    MemKeys,
}

/// <summary>The resolved command line (DESIGN.md §6).</summary>
public sealed class RedireplOptions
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

    /// <summary><c>-o &lt;file&gt;</c>: redirepl extension — stream the reply payload to a file.</summary>
    public string? OutputFile { get; set; }

    /// <summary>
    /// <c>--decode &lt;chain&gt;</c>: redirepl extension — decode reply values through a codec chain.
    /// Null leaves payloads untouched.
    /// </summary>
    public CodecChain? Decode { get; set; }

    /// <summary>
    /// <c>--encode &lt;chain&gt;</c>: redirepl extension — transform the stdin argument before sending.
    /// Empty leaves it untouched.
    /// </summary>
    public IReadOnlyList<string> Encode { get; set; } = [];

    public string[] Command { get; set; } = [];

    /// <summary>
    /// The special mode selected on the command line, if any. These are mutually exclusive and
    /// none of them takes a command, so one field beats a bool per flag.
    /// </summary>
    public RedireplMode Mode { get; set; }

    /// <summary><c>--latency-history</c>: keep sampling, printing one line per window.</summary>
    public bool LatencyHistory { get; set; }

    /// <summary><c>--mono</c>: the greyscale palette for <c>--latency-dist</c>.</summary>
    public bool Mono { get; set; }

    /// <summary><c>-c</c>: follow <c>MOVED</c>/<c>ASK</c> redirects from a cluster.</summary>
    public bool Cluster { get; set; }

    /// <summary>
    /// <c>--memkeys-samples</c>: how many elements <c>MEMORY USAGE</c> samples. Null omits the
    /// clause entirely and lets the server decide.
    /// </summary>
    public int? MemkeysSamples { get; set; }

    /// <summary>
    /// <c>--latency-percentiles</c>, kept as the text the user typed so the labels read back the
    /// same way (<c>p99.9</c>, not <c>p99.90</c>).
    /// </summary>
    public IReadOnlyList<string> LatencyPercentiles { get; set; } = ["50", "99", "99.9"];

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
