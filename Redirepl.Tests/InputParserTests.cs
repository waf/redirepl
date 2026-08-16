using System.Text;
using Redirepl.Repl;

namespace Redirepl.Tests;

/// <summary>
/// redis-cli quoting rules (DESIGN.md §8.3). Every expectation here was verified by piping the
/// same line into redis-cli 8.10.0.
/// </summary>
public sealed class InputParserTests
{
    [Theory]
    [InlineData("GET key", new[] { "GET", "key" })]
    [InlineData("  GET   key  ", new[] { "GET", "key" })]
    [InlineData("SET k \"hello world\"", new[] { "SET", "k", "hello world" })]
    [InlineData("SET k 'hello world'", new[] { "SET", "k", "hello world" })]
    [InlineData("SET k \"\"", new[] { "SET", "k", "" })]
    [InlineData("SET k a\"b\"", new[] { "SET", "k", "ab" })]
    [InlineData("SET k \"a\\tb\\nc\"", new[] { "SET", "k", "a\tb\nc" })]
    [InlineData("SET k 'lit\\'eral'", new[] { "SET", "k", "lit'eral" })]
    // Backslash escapes only apply inside double quotes.
    [InlineData("SET k 'a\\tb'", new[] { "SET", "k", "a\\tb" })]
    // An unknown escape yields the literal character.
    [InlineData("SET k \"a\\zb\"", new[] { "SET", "k", "azb" })]
    [InlineData("SET k \"a\\\\b\"", new[] { "SET", "k", "a\\b" })]
    [InlineData("SET k \"a\\\"b\"", new[] { "SET", "k", "a\"b" })]
    public void Tokenizes_like_redis_cli(string line, string[] expected)
    {
        ParsedCommand parsed = InputParser.Parse(line);

        Assert.False(parsed.IsError, parsed.Error);
        Assert.Equal(expected, parsed.Arguments.Select(a => a.Text));
    }

    [Fact]
    public void Hex_escapes_produce_raw_bytes_and_are_binary_safe()
    {
        ParsedCommand parsed = InputParser.Parse("SET k \"x\\x41y\"");

        Assert.Equal("xAy", parsed.Arguments[2].Text);

        // \x00 and \xff must survive as bytes, which is why tokens are not strings.
        ParsedCommand binary = InputParser.Parse("SET k \"\\x00\\xff\\x0d\\x0a\"");

        Assert.Equal([0x00, 0xff, 0x0d, 0x0a], binary.Arguments[2].Value);
    }

    [Fact]
    public void Hex_escapes_are_not_recognised_outside_double_quotes()
    {
        Assert.Equal("\\x41", InputParser.Parse("SET k '\\x41'").Arguments[2].Text);
        Assert.Equal("\\x41", InputParser.Parse("SET k \\x41").Arguments[2].Text);
    }

    [Theory]
    [InlineData("SET k \"oops")]
    [InlineData("SET k 'oops")]
    // A closing quote must be followed by whitespace or end of line.
    [InlineData("SET k \"ab\"c")]
    [InlineData("SET k 'ab'c")]
    public void Malformed_quoting_is_rejected_the_way_redis_cli_rejects_it(string line)
    {
        ParsedCommand parsed = InputParser.Parse(line);

        Assert.True(parsed.IsError);
        Assert.Equal(InputParser.InvalidArgumentsMessage, parsed.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void Blank_lines_are_empty_not_errors(string line)
    {
        ParsedCommand parsed = InputParser.Parse(line);

        Assert.False(parsed.IsError);
        Assert.True(parsed.IsEmpty);
    }

    [Fact]
    public void A_leading_integer_is_a_repeat_count()
    {
        ParsedCommand parsed = InputParser.Parse("3 INCR x");

        Assert.Equal(3, parsed.Repeat);
        Assert.Equal(["INCR", "x"], parsed.Arguments.Select(a => a.Text));
        Assert.Equal("INCR", parsed.CommandName);
    }

    [Fact]
    public void A_lone_integer_is_a_command_name_not_a_repeat_count()
    {
        ParsedCommand parsed = InputParser.Parse("5");

        Assert.Equal(1, parsed.Repeat);
        Assert.Equal(["5"], parsed.Arguments.Select(a => a.Text));
    }

    [Theory]
    [InlineData("0 PING")]
    [InlineData("-1 PING")]
    public void A_repeat_count_below_one_is_rejected(string line)
    {
        ParsedCommand parsed = InputParser.Parse(line);

        Assert.True(parsed.IsError);
        Assert.Equal(InputParser.InvalidRepeatMessage, parsed.Error);
    }

    [Fact]
    public void A_non_numeric_first_token_is_not_a_repeat_count()
    {
        ParsedCommand parsed = InputParser.Parse("GET 5");

        Assert.Equal(1, parsed.Repeat);
        Assert.Equal(["GET", "5"], parsed.Arguments.Select(a => a.Text));
    }

    [Fact]
    public void Command_name_is_upper_cased_for_lookup()
    {
        Assert.Equal("GET", InputParser.Parse("get k").CommandName);
        Assert.Equal("", InputParser.Parse("").CommandName);
    }

    [Fact]
    public void Tokens_carry_their_span_in_the_original_line_for_highlighting()
    {
        ParsedCommand parsed = InputParser.Parse("GET \"my key\" 42");

        Assert.Equal(3, parsed.Tokens.Count);

        Assert.Equal(0, parsed.Tokens[0].Start);
        Assert.Equal(3, parsed.Tokens[0].Length);
        Assert.Equal(InputTokenKind.Unquoted, parsed.Tokens[0].Kind);

        // The span covers the quotes, so the highlighter can colour them too.
        Assert.Equal(4, parsed.Tokens[1].Start);
        Assert.Equal(8, parsed.Tokens[1].Length);
        Assert.Equal(InputTokenKind.DoubleQuoted, parsed.Tokens[1].Kind);
        Assert.Equal("my key", parsed.Tokens[1].Text);

        Assert.Equal(13, parsed.Tokens[2].Start);
        Assert.Equal(2, parsed.Tokens[2].Length);
    }

    [Fact]
    public void Non_ascii_input_is_encoded_as_utf8_including_surrogate_pairs()
    {
        ParsedCommand parsed = InputParser.Parse("SET k \"héllo 🎉\"");

        Assert.Equal(Encoding.UTF8.GetBytes("héllo 🎉"), parsed.Arguments[2].Value);
    }

    [Fact]
    public void Repeat_prefix_is_excluded_from_arguments_but_kept_in_tokens()
    {
        ParsedCommand parsed = InputParser.Parse("10 PING");

        Assert.Equal(2, parsed.Tokens.Count);
        Assert.Single(parsed.Arguments);
        Assert.Equal(1, parsed.FirstArgumentIndex);
    }
}
