using System.CommandLine;
using System.CommandLine.Help;
using System.Globalization;
using System.Text;
using Redirepl.Codecs;
using Redirepl.Rendering;
using Redirepl.Repl;

namespace Redirepl.Cli;

/// <summary>
/// redis-cli-compatible argument parsing built on System.CommandLine 3.0-preview
/// (DESIGN.md §6.1).
/// </summary>
/// <remarks>
/// The whole grammar hangs off <see cref="Argument{T}.CaptureRemainingTokens"/>: once the first
/// positional token is seen, every later token is taken verbatim. That is what makes
/// <c>redirepl GET -h</c>, <c>redirepl LPUSH mylist -5</c> and a trailing literal <c>--</c> behave the
/// way redis-cli does, while leading options still parse normally.
/// </remarks>
internal sealed class RedireplCommandLine
{
    private readonly Option<string> _host = new("-h") { Description = "Server hostname (default 127.0.0.1)." };
    private readonly Option<int> _port = new("-p") { Description = "Server port (default 6379)." };
    private readonly Option<string> _socket = new("-s") { Description = "Server socket (overrides hostname and port)." };
    private readonly Option<int> _database = new("-n") { Description = "Database number." };
    private readonly Option<string> _password = new("-a") { Description = "Password to use when connecting." };
    private readonly Option<string> _user = new("--user") { Description = "Used to send ACL style 'AUTH username pass'." };
    private readonly Option<string> _pass = new("--pass") { Description = "Alias of -a." };
    private readonly Option<bool> _askPass = new("--askpass") { Description = "Force prompting for the password." };
    private readonly Option<bool> _noAuthWarning = new("--no-auth-warning") { Description = "Don't show warning when using a password on the command line." };
    private readonly Option<string> _uri = new("-u") { Description = "Server URI, e.g. redis://user:pass@host:port/db." };
    private readonly Option<string> _clientName = new("--name") { Description = "Set the client name for this connection." };
    private readonly Option<bool> _stdinLastArg = new("-x") { Description = "Read the last argument from STDIN." };
    private readonly Option<string> _stdinTag = new("-X") { Description = "Read the argument matching <tag> from STDIN." };
    private readonly Option<long> _repeat = new("-r") { Description = "Execute the command N times (-1 for forever)." };
    private readonly Option<double> _interval = new("-i") { Description = "Wait <seconds> between repetitions." };
    private readonly Option<bool> _raw = new("--raw") { Description = "Use raw formatting for replies." };
    private readonly Option<bool> _noRaw = new("--no-raw") { Description = "Force formatted output even when STDOUT is not a tty." };
    private readonly Option<bool> _json = new("--json") { Description = "Output in JSON format." };
    private readonly Option<bool> _quotedJson = new("--quoted-json") { Description = "Same as --json, but produce ASCII-safe quoted strings, not Unicode." };
    private readonly Option<bool> _csv = new("--csv") { Description = "Output in CSV format." };
    private readonly Option<string> _multiBulkDelimiter = new("-d") { Description = "Delimiter between response elements (default \\n)." };
    private readonly Option<string> _commandDelimiter = new("-D") { Description = "Delimiter between responses (default \\n)." };
    private readonly Option<bool> _exitOnError = new("-e") { Description = "Return exit code 1 if the command returns an error reply." };
    private readonly Option<double> _connectTimeout = new("-t") { Description = "Server connection timeout in seconds." };
    private readonly Option<string> _showPushes = new("--show-pushes") { Description = "Whether to print RESP3 push messages (yes|no)." };
    private readonly Option<string> _decode = new("--decode") { Description = "redirepl extension: decode reply values through a codec chain, e.g. auto or zstd,json." };
    private readonly Option<string> _encode = new("--encode") { Description = "redirepl extension: encode the stdin argument through a codec chain before sending it." };
    private readonly Option<string> _outputFile = new("-o") { Description = "redirepl extension: stream the reply payload to <file>." };
    private readonly Option<bool> _resp2 = new("-2") { Description = "Not supported: redirepl speaks RESP3 only." };
    private readonly Option<bool> _resp3 = new("-3") { Description = "Use RESP3 (already the default; accepted for redis-cli compatibility)." };
    private readonly Option<bool> _tls = new("--tls") { Description = "Establish a secure TLS connection." };
    private readonly Option<string> _sni = new("--sni") { Description = "Server name indication for TLS." };
    private readonly Option<string> _caCert = new("--cacert") { Description = "CA certificate file to verify with." };
    private readonly Option<string> _caCertDir = new("--cacertdir") { Description = "Directory where trusted CA certificates are stored." };
    private readonly Option<bool> _insecure = new("--insecure") { Description = "Allow an insecure TLS connection by skipping certificate validation." };
    private readonly Option<string> _clientCert = new("--cert") { Description = "Client certificate to authenticate with." };
    private readonly Option<string> _clientKey = new("--key") { Description = "Private key file to authenticate with." };
    private readonly Option<string> _tlsCiphers = new("--tls-ciphers") { Description = "Preferred ciphers for TLS 1.2 and below, separated by ':'." };
    private readonly Option<string> _tlsCipherSuites = new("--tls-ciphersuites") { Description = "Preferred cipher suites for TLS 1.3, separated by ':'." };
    private readonly Option<bool> _scan = new("--scan") { Description = "List all keys using the SCAN command." };
    private readonly Option<bool> _stat = new("--stat") { Description = "Print rolling stats about the server: keys, memory, clients, requests." };
    private readonly Option<bool> _latency = new("--latency") { Description = "Sample round-trip latency continuously; prints once and exits when output is redirected." };
    private readonly Option<bool> _latencyHistory = new("--latency-history") { Description = "As --latency, but print one summary line per interval instead of updating in place." };
    private readonly Option<bool> _latencyDist = new("--latency-dist") { Description = "Show a coloured latency distribution chart." };
    private readonly Option<bool> _mono = new("--mono") { Description = "Use a greyscale palette for --latency-dist." };
    private readonly Option<string> _latencyPercentiles = new("--latency-percentiles") { Description = "Comma-separated percentiles to report (default 50,99,99.9)." };
    private readonly Option<bool> _cluster = new("-c") { Description = "Follow MOVED/ASK redirects from a cluster." };
    private readonly Option<bool> _bigKeys = new("--bigkeys") { Description = "Sample the keyspace for the biggest key of each type." };
    private readonly Option<bool> _memKeys = new("--memkeys") { Description = "As --bigkeys, but measured with MEMORY USAGE." };
    private readonly Option<int> _memKeysSamples = new("--memkeys-samples") { Description = "Elements MEMORY USAGE samples per key; implies --memkeys." };
    private readonly Option<string> _pattern = new("--pattern") { Description = "Keys pattern for --scan (default: *)." };
    private readonly Option<string> _quotedPattern = new("--quoted-pattern") { Description = "Same as --pattern, but the string can be quoted to pass non-printable bytes." };
    private readonly Option<int> _count = new("--count") { Description = "COUNT option for --scan (default: 10)." };

    private readonly Argument<string[]> _command = new("cmd")
    {
        Description = "Command and arguments to run. Everything after the first word is taken verbatim.",
        Arity = ArgumentArity.ZeroOrMore,
        CaptureRemainingTokens = true,
    };

    public RedireplCommandLine()
    {
        Root = new RootCommand("redirepl — a Redis/Valkey command-line client with RESP3, streaming and codecs.");

        // redis-cli owns -h for the host, so take it away from the built-in help option first.
        foreach (HelpOption help in Root.Options.OfType<HelpOption>())
        {
            help.Aliases.Remove("-h");
        }

        // redis-cli's -v prints the version; alias it onto the built-in option rather than
        // competing with it.
        foreach (VersionOption version in Root.Options.OfType<VersionOption>())
        {
            version.Aliases.Add("-v");
        }

        _host.DefaultValueFactory = _ => "127.0.0.1";
        _port.DefaultValueFactory = _ => 6379;
        _repeat.DefaultValueFactory = _ => 1;

        Root.Options.Add(_host);
        Root.Options.Add(_port);
        Root.Options.Add(_socket);
        Root.Options.Add(_database);
        Root.Options.Add(_password);
        Root.Options.Add(_user);
        Root.Options.Add(_pass);
        Root.Options.Add(_askPass);
        Root.Options.Add(_noAuthWarning);
        Root.Options.Add(_uri);
        Root.Options.Add(_clientName);
        Root.Options.Add(_stdinLastArg);
        Root.Options.Add(_stdinTag);
        Root.Options.Add(_repeat);
        Root.Options.Add(_interval);
        Root.Options.Add(_raw);
        Root.Options.Add(_noRaw);
        Root.Options.Add(_json);
        Root.Options.Add(_quotedJson);
        Root.Options.Add(_csv);
        Root.Options.Add(_multiBulkDelimiter);
        Root.Options.Add(_commandDelimiter);
        Root.Options.Add(_exitOnError);
        Root.Options.Add(_connectTimeout);
        Root.Options.Add(_showPushes);
        Root.Options.Add(_decode);
        Root.Options.Add(_encode);
        Root.Options.Add(_outputFile);
        Root.Options.Add(_resp2);
        Root.Options.Add(_resp3);
        Root.Options.Add(_tls);
        Root.Options.Add(_sni);
        Root.Options.Add(_caCert);
        Root.Options.Add(_caCertDir);
        Root.Options.Add(_insecure);
        Root.Options.Add(_clientCert);
        Root.Options.Add(_clientKey);
        Root.Options.Add(_tlsCiphers);
        Root.Options.Add(_tlsCipherSuites);
        Root.Options.Add(_scan);
        Root.Options.Add(_stat);
        Root.Options.Add(_latency);
        Root.Options.Add(_latencyHistory);
        Root.Options.Add(_latencyDist);
        Root.Options.Add(_mono);
        Root.Options.Add(_latencyPercentiles);
        Root.Options.Add(_cluster);
        Root.Options.Add(_bigKeys);
        Root.Options.Add(_memKeys);
        Root.Options.Add(_memKeysSamples);
        Root.Options.Add(_pattern);
        Root.Options.Add(_quotedPattern);
        Root.Options.Add(_count);
        Root.Arguments.Add(_command);
    }

    public RootCommand Root { get; }

    /// <summary>
    /// Redis keys and values routinely start with <c>@</c>, so response-file expansion must be off;
    /// POSIX bundling is disabled alongside it to avoid <c>-xyz</c> surprises.
    /// </summary>
    public static ParserConfiguration Configuration { get; } = new()
    {
        ResponseFileTokenReplacer = null,
        EnablePosixBundling = false,
    };

    public ParseResult Parse(IReadOnlyList<string> args) => Root.Parse(args, Configuration);

    /// <summary>
    /// Converts a successful parse into <see cref="RedireplOptions"/>.
    /// </summary>
    /// <remarks>
    /// Callers must check <see cref="ParseResult.Errors"/> first: <c>GetValue</c> throws on
    /// conversion errors.
    /// </remarks>
    public bool TryBind(ParseResult result, out RedireplOptions options, out string error)
    {
        options = new RedireplOptions();
        error = "";

        if (result.GetValue(_resp2))
        {
            error = "redirepl speaks RESP3 only and does not support -2. Use redis-cli for RESP2 servers.";
            return false;
        }

        string[] command = result.GetValue(_command) ?? [];

        // A leading '--' is the standard separator; strip it so it isn't sent as a command word.
        if (command.Length > 0 && command[0] == "--")
        {
            command = command[1..];
        }

        // CaptureRemainingTokens means an unknown leading option silently becomes the command name,
        // so reject that explicitly the way redis-cli rejects unrecognised options.
        if (command.Length > 0 && command[0].StartsWith('-') && command[0].Length > 1)
        {
            error = $"Unrecognized option or bad number of args for: '{command[0]}'";
            return false;
        }

        options.Command = command;

        if (result.GetValue(_uri) is { } uri && !RedisUri.TryApply(uri, options, out error))
        {
            return false;
        }

        // Explicit flags win over anything the URI supplied.
        if (result.GetResult(_host) is { Implicit: false })
        {
            options.Host = result.GetValue(_host)!;
        }

        if (result.GetResult(_port) is { Implicit: false })
        {
            options.Port = result.GetValue(_port);
        }

        if (result.GetResult(_database) is not null)
        {
            options.Database = result.GetValue(_database);
        }

        options.UnixSocket = result.GetValue(_socket) ?? options.UnixSocket;
        options.ClientName = result.GetValue(_clientName) ?? options.ClientName;

        if (!TryBindTls(result, options, out error))
        {
            return false;
        }

        if ((result.GetValue(_password) ?? result.GetValue(_pass)) is { } password)
        {
            options.Password = password;
            options.PasswordCameFromCommandLine = true;
        }

        if (result.GetValue(_user) is { } user)
        {
            options.User = user;
        }

        options.NoAuthWarning = result.GetValue(_noAuthWarning);
        options.Cluster = result.GetValue(_cluster);

        if (result.GetValue(_askPass))
        {
            options.Password = ReadPasswordFromConsole();
            options.PasswordCameFromCommandLine = false;
        }
        else if (options.Password is null)
        {
            options.Password =
                Environment.GetEnvironmentVariable("REDIREPL_AUTH") ??
                Environment.GetEnvironmentVariable("REDISCLI_AUTH");
        }

        options.StdinLastArg = result.GetValue(_stdinLastArg);
        options.StdinTag = result.GetValue(_stdinTag);
        options.Repeat = result.GetValue(_repeat);
        options.Interval = result.GetValue(_interval);
        options.ExitOnError = result.GetValue(_exitOnError);
        options.ConnectTimeout = result.GetValue(_connectTimeout);
        options.OutputFile = result.GetValue(_outputFile);

        if (result.GetValue(_decode) is { } decode)
        {
            if (!CodecChain.TryParse(decode, out CodecChain chain, out error))
            {
                return false;
            }

            options.Decode = chain;
        }

        if (result.GetValue(_encode) is { } encode)
        {
            if (!CodecEncoder.TryParseChain(encode, out IReadOnlyList<string> steps, out error))
            {
                return false;
            }

            options.Encode = steps;
        }

        if (result.GetValue(_multiBulkDelimiter) is { } multiBulk)
        {
            options.MultiBulkDelimiter = Encoding.UTF8.GetBytes(multiBulk);
        }

        if (result.GetValue(_commandDelimiter) is { } commandDelimiter)
        {
            options.CommandDelimiter = Encoding.UTF8.GetBytes(commandDelimiter);
        }
        else if (options.OutputFile is not null)
        {
            // -o is defined as `--raw -D "" > file` (DESIGN.md §9.2), so the reply terminator is
            // dropped and the file holds exactly the value bytes.
            options.CommandDelimiter = [];
        }

        if (!TryBindFormat(result, options, out error))
        {
            return false;
        }

        if (result.GetValue(_showPushes) is { } showPushes)
        {
            if (!TryParseYesNo(showPushes, out bool show))
            {
                error = $"--show-pushes expects 'yes' or 'no', got '{showPushes}'.";
                return false;
            }

            options.ShowPushes = show;
        }

        if (!TryBindModes(result, options, out error))
        {
            return false;
        }

        if (options.StdinLastArg && options.StdinTag is not null)
        {
            error = "-x and -X cannot be combined.";
            return false;
        }

        if (options.Repeat == 0)
        {
            error = "-r expects a non-zero repeat count (use -1 to repeat forever).";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves the output-format flags into a single <see cref="OutputFormat"/>.
    /// </summary>
    /// <remarks>
    /// redis-cli lets the last format flag on the line win, which silently discards the others.
    /// redirepl reports the conflict instead — the flags select mutually exclusive formats, and there
    /// is no reading of <c>--csv --json</c> that does what the user meant. The one pairing that is
    /// not a conflict is <c>--json --quoted-json</c>, since <c>--quoted-json</c> is defined as
    /// "same as --json, but…".
    /// </remarks>
    private bool TryBindFormat(ParseResult result, RedireplOptions options, out string error)
    {
        error = "";

        var requested = new List<(string Flag, OutputFormat Format)>();
        if (result.GetValue(_noRaw))
        {
            requested.Add(("--no-raw", OutputFormat.Tty));
        }

        if (result.GetValue(_raw))
        {
            requested.Add(("--raw", OutputFormat.Raw));
        }

        if (result.GetValue(_csv))
        {
            requested.Add(("--csv", OutputFormat.Csv));
        }

        if (result.GetValue(_quotedJson))
        {
            requested.Add(("--quoted-json", OutputFormat.QuotedJson));
        }
        else if (result.GetValue(_json))
        {
            requested.Add(("--json", OutputFormat.Json));
        }

        if (requested.Count > 1)
        {
            error = $"{string.Join(" and ", requested.Select(r => $"'{r.Flag}'"))} select different " +
                    "output formats; pass only one.";
            return false;
        }

        if (requested.Count == 1)
        {
            options.Format = requested[0].Format;
        }

        return true;
    }

    /// <summary>
    /// Binds the TLS flags. Any of them implies <c>--tls</c>, since passing a certificate to a
    /// plaintext connection can only be a mistake — and a silent one, which is worse.
    /// </summary>
    private bool TryBindTls(ParseResult result, RedireplOptions options, out string error)
    {
        error = "";

        options.Sni = result.GetValue(_sni);
        options.CaCertificateFile = result.GetValue(_caCert);
        options.CaCertificateDirectory = result.GetValue(_caCertDir);
        options.InsecureTls = result.GetValue(_insecure);
        options.ClientCertificateFile = result.GetValue(_clientCert);
        options.ClientKeyFile = result.GetValue(_clientKey);
        options.TlsCiphers = result.GetValue(_tlsCiphers);
        options.TlsCipherSuites = result.GetValue(_tlsCipherSuites);

        options.UseTls |= result.GetValue(_tls) ||
                          options.Sni is not null ||
                          options.CaCertificateFile is not null ||
                          options.CaCertificateDirectory is not null ||
                          options.InsecureTls ||
                          options.ClientCertificateFile is not null ||
                          options.TlsCiphers is not null ||
                          options.TlsCipherSuites is not null;

        if (options.ClientKeyFile is not null && options.ClientCertificateFile is null)
        {
            error = "--key needs --cert: a private key is only useful alongside the certificate it belongs to.";
            return false;
        }

        foreach ((string flag, string? path) in new[]
                 {
                     ("--cacert", options.CaCertificateFile),
                     ("--cert", options.ClientCertificateFile),
                     ("--key", options.ClientKeyFile),
                 })
        {
            if (path is not null && !File.Exists(path))
            {
                error = $"{flag} file not found: {path}";
                return false;
            }
        }

        if (options.CaCertificateDirectory is { } directory && !Directory.Exists(directory))
        {
            error = $"--cacertdir directory not found: {directory}";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Selects the special mode, if any, and binds its options.
    /// </summary>
    /// <remarks>
    /// The modes replace running a command rather than modifying one, so they are mutually
    /// exclusive and none of them accepts a command. Both are reported instead of being silently
    /// resolved, which is where redis-cli's precedence rules are impossible to remember.
    /// </remarks>
    private bool TryBindModes(ParseResult result, RedireplOptions options, out string error)
    {
        error = "";

        var selected = new List<(string Flag, RedireplMode Mode, string Describes)>();
        if (result.GetValue(_scan))
        {
            selected.Add(("--scan", RedireplMode.Scan, "lists keys"));
        }

        if (result.GetValue(_stat))
        {
            selected.Add(("--stat", RedireplMode.Stat, "watches the server"));
        }

        if (result.GetValue(_latencyDist))
        {
            selected.Add(("--latency-dist", RedireplMode.LatencyDist, "charts latency"));
        }

        // --latency-history implies --latency, as in redis-cli, so they are one selection.
        options.LatencyHistory = result.GetValue(_latencyHistory);
        if (result.GetValue(_latency) || options.LatencyHistory)
        {
            selected.Add((options.LatencyHistory ? "--latency-history" : "--latency",
                RedireplMode.Latency, "samples latency"));
        }

        if (result.GetValue(_bigKeys))
        {
            selected.Add(("--bigkeys", RedireplMode.BigKeys, "samples the keyspace"));
        }

        // --memkeys-samples implies --memkeys, the same way --latency-history implies --latency.
        if (!TryBindMemkeysSamples(result, options, out error))
        {
            return false;
        }

        if (result.GetValue(_memKeys) || options.MemkeysSamples is not null)
        {
            selected.Add(("--memkeys", RedireplMode.MemKeys, "samples the keyspace"));
        }

        if (selected.Count > 1)
        {
            error = $"{string.Join(" and ", selected.Select(s => $"'{s.Flag}'"))} are separate modes; " +
                    "pass only one.";
            return false;
        }

        if (selected.Count == 1)
        {
            options.Mode = selected[0].Mode;
        }

        options.Mono = result.GetValue(_mono);

        if (!TryBindPercentiles(result, options, out error))
        {
            return false;
        }

        if (result.GetValue(_count) is var count and > 0)
        {
            options.ScanCount = count;
        }
        else if (result.GetResult(_count) is not null)
        {
            error = "--count expects a positive number.";
            return false;
        }

        if (result.GetValue(_pattern) is { } pattern)
        {
            options.ScanPattern = Encoding.UTF8.GetBytes(pattern);
        }

        if (result.GetValue(_quotedPattern) is { } quoted)
        {
            // One token, unquoted by the same tokenizer the REPL uses, so `--quoted-pattern
            // "key:\x00*"` reaches the server as the bytes it names.
            if (!InputParser.TryTokenize(quoted, out List<InputToken> tokens, out _) || tokens.Count != 1)
            {
                error = "Invalid quoted string specified for --quoted-pattern.";
                return false;
            }

            options.ScanPattern = tokens[0].Value;
        }

        if (options.Command.Length > 0 && selected.Count == 1)
        {
            error = $"{selected[0].Flag} {selected[0].Describes} and takes no command, " +
                    $"but '{options.Command[0]}' was given.";
            return false;
        }

        return true;
    }

    private bool TryBindMemkeysSamples(ParseResult result, RedireplOptions options, out string error)
    {
        error = "";

        if (result.GetResult(_memKeysSamples) is null)
        {
            return true;
        }

        int samples = result.GetValue(_memKeysSamples);
        if (samples < 0)
        {
            error = "--memkeys-samples value should be positive.";
            return false;
        }

        options.MemkeysSamples = samples;
        return true;
    }

    /// <summary>Parses <c>--latency-percentiles</c>, keeping each label as the user typed it.</summary>
    private bool TryBindPercentiles(ParseResult result, RedireplOptions options, out string error)
    {
        error = "";

        if (result.GetValue(_latencyPercentiles) is not { } list)
        {
            return true;
        }

        string[] labels = [.. list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
        if (labels.Length == 0)
        {
            error = "Invalid --latency-percentiles list.";
            return false;
        }

        foreach (string label in labels)
        {
            if (!double.TryParse(label, CultureInfo.InvariantCulture, out double percentile) ||
                percentile is < 0 or > 100)
            {
                error = $"Invalid percentile '{label}' in --latency-percentiles " +
                        "(must be a number between 0 and 100).";
                return false;
            }
        }

        options.LatencyPercentiles = labels;
        return true;
    }

    private static bool TryParseYesNo(string value, out bool result)
    {
        switch (value.ToLowerInvariant())
        {
            case "yes":
            case "y":
            case "true":
            case "1":
                result = true;
                return true;
            case "no":
            case "n":
            case "false":
            case "0":
                result = false;
                return true;
            default:
                result = false;
                return false;
        }
    }

    private static string ReadPasswordFromConsole()
    {
        Console.Error.Write("Enter password: ");
        var password = new StringBuilder();
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return password.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (password.Length > 0)
                {
                    password.Length--;
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                password.Append(key.KeyChar);
            }
        }
    }
}
