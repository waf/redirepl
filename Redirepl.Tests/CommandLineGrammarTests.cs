using System.CommandLine;
using Redirepl.Cli;
using Redirepl.Rendering;

namespace Redirepl.Tests;

/// <summary>
/// The redis-cli argument grammar (DESIGN.md §6.1). These are in-process parser tests, so they
/// pin the behaviours that <c>Argument.CaptureRemainingTokens</c> is relied on for.
/// </summary>
public sealed class CommandLineGrammarTests
{
    [Fact]
    public void Leading_options_bind_and_the_rest_becomes_the_command()
    {
        RedireplOptions options = Bind("-h", "myhost", "-p", "6380", "GET", "key");

        Assert.Equal("myhost", options.Connection.Host);
        Assert.Equal(6380, options.Connection.Port);
        Assert.Equal(["GET", "key"], options.Command);
    }

    [Fact]
    public void Dash_h_binds_to_host_not_help()
    {
        ParseResult result = new RedireplCommandLine().Parse(["-h", "myhost", "PING"]);

        Assert.Empty(result.Errors);
        Assert.Null(result.Action);
    }

    [Theory]
    // Everything after the first positional is taken verbatim, exactly like redis-cli.
    [InlineData(new[] { "GET", "-h" }, new[] { "GET", "-h" })]
    [InlineData(new[] { "LPUSH", "mylist", "-5" }, new[] { "LPUSH", "mylist", "-5" })]
    [InlineData(new[] { "SET", "k", "--decode" }, new[] { "SET", "k", "--decode" })]
    [InlineData(new[] { "SET", "k", "--" }, new[] { "SET", "k", "--" })]
    [InlineData(new[] { "SET", "k", "-p", "1" }, new[] { "SET", "k", "-p", "1" })]
    public void Option_lookalikes_after_the_command_are_captured_verbatim(string[] args, string[] expected)
    {
        RedireplOptions options = Bind(args);

        Assert.Equal(expected, options.Command);
        Assert.Equal(6379, options.Connection.Port);
    }

    [Fact]
    public void At_prefixed_arguments_survive_because_response_files_are_disabled()
    {
        RedireplOptions options = Bind("SET", "@key", "@value");

        Assert.Equal(["SET", "@key", "@value"], options.Command);
    }

    [Fact]
    public void A_leading_double_dash_separator_is_stripped()
    {
        RedireplOptions options = Bind("-p", "6380", "--", "GET", "key");

        Assert.Equal(6380, options.Connection.Port);
        Assert.Equal(["GET", "key"], options.Command);
    }

    [Fact]
    public void A_leading_unknown_option_is_a_usage_error()
    {
        var parser = new RedireplCommandLine();
        ParseResult result = parser.Parse(["--badopt", "GET", "k"]);

        Assert.Empty(result.Errors);
        Assert.False(parser.TryBind(result, out _, out string error));
        Assert.Contains("--badopt", error);
    }

    [Fact]
    public void Resp2_is_rejected_with_a_pointer_to_redis_cli()
    {
        var parser = new RedireplCommandLine();
        ParseResult result = parser.Parse(["-2", "PING"]);

        Assert.False(parser.TryBind(result, out _, out string error));
        Assert.Contains("RESP3 only", error);
        Assert.Contains("redis-cli", error);
    }

    [Fact]
    public void Resp3_is_accepted_as_a_no_op_since_it_is_already_the_default()
    {
        RedireplOptions options = Bind("-3", "PING");

        Assert.Equal(["PING"], options.Command);
    }

    [Fact]
    public void Conversion_errors_are_reported_before_binding()
    {
        ParseResult result = new RedireplCommandLine().Parse(["-p", "not-a-number", "PING"]);

        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void Help_and_version_bind_an_action_for_the_library_to_run()
    {
        Assert.NotNull(new RedireplCommandLine().Parse(["--help"]).Action);
        Assert.NotNull(new RedireplCommandLine().Parse(["--version"]).Action);
        Assert.NotNull(new RedireplCommandLine().Parse(["-v"]).Action);
    }

    [Theory]
    [InlineData("redis://localhost", "localhost", 6379, 0, null, null)]
    [InlineData("redis://localhost:6380", "localhost", 6380, 0, null, null)]
    [InlineData("redis://localhost:6380/3", "localhost", 6380, 3, null, null)]
    [InlineData("redis://alice:s3cret@localhost:6380/2", "localhost", 6380, 2, "alice", "s3cret")]
    [InlineData("redis://:justapass@localhost", "localhost", 6379, 0, null, "justapass")]
    public void Uri_parsing(string uri, string host, int port, int database, string? user, string? password)
    {
        RedireplOptions options = Bind("-u", uri, "PING");

        Assert.Equal(host, options.Connection.Host);
        Assert.Equal(port, options.Connection.Port);
        Assert.Equal(database, options.Connection.Database);
        Assert.Equal(user, options.Connection.User);
        Assert.Equal(password, options.Connection.Password);
    }

    [Fact]
    public void Uri_percent_encoding_is_decoded()
    {
        RedireplOptions options = Bind("-u", "redis://user:p%40ss%3Aword@localhost", "PING");

        Assert.Equal("p@ss:word", options.Connection.Password);
    }

    [Fact]
    public void Rediss_uri_selects_tls()
    {
        RedireplOptions options = Bind("-u", "rediss://localhost", "PING");

        Assert.True(options.Connection.UseTls);
    }

    [Fact]
    public void Uri_query_parameters_are_rejected()
    {
        var parser = new RedireplCommandLine();
        ParseResult result = parser.Parse(["-u", "redis://localhost?timeout=5", "PING"]);

        Assert.False(parser.TryBind(result, out _, out string error));
        Assert.Contains("query parameters", error);
    }

    [Fact]
    public void Explicit_flags_win_over_the_uri()
    {
        RedireplOptions options = Bind("-u", "redis://uri-host:1234", "-h", "flag-host", "PING");

        Assert.Equal("flag-host", options.Connection.Host);
        Assert.Equal(1234, options.Connection.Port);
    }

    [Fact]
    public void Delimiters_and_output_flags_bind()
    {
        RedireplOptions options = Bind("-d", "|", "-D", "#", "--no-raw", "-e", "-o", "out.bin", "GET", "k");

        Assert.Equal("|"u8.ToArray(), options.MultiBulkDelimiter);
        Assert.Equal("#"u8.ToArray(), options.CommandDelimiter);
        Assert.Equal(OutputFormat.Tty, options.Format);
        Assert.True(options.ExitOnError);
        Assert.Equal("out.bin", options.OutputFile);
    }

    [Theory]
    [InlineData("--json", OutputFormat.Json)]
    [InlineData("--quoted-json", OutputFormat.QuotedJson)]
    [InlineData("--csv", OutputFormat.Csv)]
    [InlineData("--raw", OutputFormat.Raw)]
    [InlineData("--no-raw", OutputFormat.Tty)]
    public void Each_output_format_flag_binds(string flag, OutputFormat expected)
    {
        Assert.Equal(expected, Bind(flag, "GET", "k").Format);
        Assert.Null(Bind("GET", "k").Format);
    }

    [Fact]
    public void Quoted_json_implies_json_rather_than_conflicting_with_it()
    {
        Assert.Equal(OutputFormat.QuotedJson, Bind("--json", "--quoted-json", "GET", "k").Format);
    }

    [Theory]
    [InlineData("--json", "--csv")]
    [InlineData("--csv", "--raw")]
    [InlineData("--raw", "--no-raw")]
    [InlineData("--quoted-json", "--no-raw")]
    public void Conflicting_output_formats_are_a_usage_error(string first, string second)
    {
        // redis-cli lets the last flag silently win. There is no reading of `--csv --json` that
        // does what the user meant, so redirepl reports it instead.
        var parser = new RedireplCommandLine();
        ParseResult result = parser.Parse([first, second, "GET", "k"]);

        Assert.False(parser.TryBind(result, out _, out string error));
        Assert.Contains(first, error);
        Assert.Contains(second, error);
    }

    [Fact]
    public void Scan_flags_bind_with_redis_cli_defaults()
    {
        RedireplOptions defaults = Bind("--scan");
        Assert.Equal(RedireplMode.Scan, defaults.Mode);
        Assert.Null(defaults.ScanPattern);
        Assert.Equal(10, defaults.ScanCount);

        RedireplOptions configured = Bind("--scan", "--pattern", "user:*", "--count", "500");
        Assert.Equal("user:*"u8.ToArray(), configured.ScanPattern);
        Assert.Equal(500, configured.ScanCount);
    }

    [Fact]
    public void A_quoted_pattern_is_unquoted_by_the_repl_tokenizer()
    {
        // The point of the flag: name bytes no shell could pass through literally.
        Assert.Equal("a\0b"u8.ToArray(), Bind("--scan", "--quoted-pattern", "\"a\\x00b\"").ScanPattern);

        var parser = new RedireplCommandLine();
        Assert.False(parser.TryBind(parser.Parse(["--scan", "--quoted-pattern", "\"oops"]), out _, out string error));
        Assert.Equal("Invalid quoted string specified for --quoted-pattern.", error);
    }

    [Theory]
    [InlineData(new[] { "--scan", "GET", "k" }, "takes no command")]
    [InlineData(new[] { "--scan", "--count", "0" }, "positive number")]
    public void Scan_misuse_is_a_usage_error(string[] args, string expected)
    {
        var parser = new RedireplCommandLine();

        Assert.False(parser.TryBind(parser.Parse(args), out _, out string error));
        Assert.Contains(expected, error);
    }

    [Fact]
    public void Dash_o_implies_an_empty_reply_terminator_unless_dash_capital_d_is_given()
    {
        Assert.Empty(Bind("-o", "out.bin", "GET", "k").CommandDelimiter);
        Assert.Equal("#"u8.ToArray(), Bind("-o", "out.bin", "-D", "#", "GET", "k").CommandDelimiter);
        Assert.Equal("\n"u8.ToArray(), Bind("GET", "k").CommandDelimiter);
    }

    [Fact]
    public void Show_pushes_accepts_yes_and_no_and_rejects_anything_else()
    {
        Assert.True(Bind("--show-pushes", "yes", "PING").ShowPushes);
        Assert.False(Bind("--show-pushes", "no", "PING").ShowPushes);
        Assert.Null(Bind("PING").ShowPushes);

        var parser = new RedireplCommandLine();
        ParseResult result = parser.Parse(["--show-pushes", "maybe", "PING"]);
        Assert.False(parser.TryBind(result, out _, out string error));
        Assert.Contains("--show-pushes", error);
    }

    [Fact]
    public void Stdin_flags_are_mutually_exclusive()
    {
        var parser = new RedireplCommandLine();
        ParseResult result = parser.Parse(["-x", "-X", "tag", "SET", "k", "tag"]);

        Assert.False(parser.TryBind(result, out _, out string error));
        Assert.Contains("-x and -X", error);
    }

    [Fact]
    public void Repeat_and_interval_bind()
    {
        RedireplOptions options = Bind("-r", "-1", "-i", "0.25", "PING");

        Assert.Equal(-1, options.Repeat);
        Assert.Equal(0.25, options.Interval);
    }

    private static RedireplOptions Bind(params string[] args)
    {
        var parser = new RedireplCommandLine();
        ParseResult result = parser.Parse(args);

        Assert.Empty(result.Errors.Select(e => e.Message));
        Assert.True(parser.TryBind(result, out RedireplOptions options, out string error), error);
        return options;
    }
}
