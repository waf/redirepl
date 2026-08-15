using Redic.Repl;
using Redic.Tests.Infrastructure;

namespace Redic.Tests;

/// <summary>
/// Differential test of the REPL tokenizer: feeds the same line to redis-cli's interactive parser
/// and compares the resulting argument bytes with <see cref="InputParser"/>'s.
/// </summary>
/// <remarks>
/// <c>ECHO</c> is the probe because it returns its argument unchanged, and raw mode writes those
/// bytes out verbatim — so redis-cli's own <c>sdssplitargs</c> output is directly observable
/// instead of being inferred from the source.
/// </remarks>
[Collection(RedisCollection.Name)]
public sealed class InputParserParityTests
{
    [RedisTheory]
    [InlineData("plain", "hello")]
    [InlineData("double quoted", "\"hello world\"")]
    [InlineData("single quoted", "'hello world'")]
    [InlineData("quote mid-token", "a\"b\"")]
    [InlineData("unknown escape", "\"a\\zb\"")]
    [InlineData("literal backslash in single quotes", "'a\\tb'")]
    [InlineData("hex escape outside quotes stays literal", "\\x41")]
    [InlineData("hex escape", "\"x\\x41y\"")]
    [InlineData("escaped backslash", "\"a\\\\b\"")]
    [InlineData("escaped quote", "\"a\\\"b\"")]
    [InlineData("escaped single quote", "'lit\\'eral'")]
    [InlineData("control escapes", "\"a\\tb\\rc\\nd\\be\"")]
    [InlineData("high bytes", "\"\\xff\\xfe\\x80\"")]
    [InlineData("nul byte", "\"a\\x00b\"")]
    [InlineData("crlf inside a value", "\"a\\x0d\\x0ab\"")]
    [InlineData("empty string", "\"\"")]
    [InlineData("utf8 literal", "héllo")]
    public async Task Tokenizer_matches_redis_cli(string label, string argument)
    {
        if (RedisCli.Path is null)
        {
            return; // redis-cli is not installed; nothing to compare against.
        }

        string line = $"ECHO {argument}";

        RedicResult theirs = await RedisCli.RunAsync(
            ["-3", "-h", RedisAvailability.Host, "-p", RedisAvailability.Port.ToString()],
            line + "\n");

        // Raw mode terminates the reply with the -D delimiter, a newline by default.
        byte[] expected = theirs.StdoutBytes;
        if (expected.Length > 0 && expected[^1] == (byte)'\n')
        {
            expected = expected[..^1];
        }

        ParsedCommand parsed = InputParser.Parse(line);

        Assert.False(parsed.IsError, $"{label}: {parsed.Error}");
        Assert.Equal(2, parsed.Arguments.Count);
        Assert.Equal(Convert.ToHexString(expected), Convert.ToHexString(parsed.Arguments[1].Value));
    }

    [RedisTheory]
    [InlineData("unterminated double quote", "ECHO \"oops")]
    [InlineData("unterminated single quote", "ECHO 'oops")]
    [InlineData("text after closing quote", "ECHO \"ab\"c")]
    public async Task Malformed_lines_are_rejected_by_both(string label, string line)
    {
        if (RedisCli.Path is null)
        {
            return;
        }

        RedicResult theirs = await RedisCli.RunAsync(
            ["-3", "-h", RedisAvailability.Host, "-p", RedisAvailability.Port.ToString()],
            line + "\n");

        Assert.Contains(InputParser.InvalidArgumentsMessage, theirs.Stdout);
        Assert.Equal(InputParser.InvalidArgumentsMessage, InputParser.Parse(line).Error);
        Assert.NotNull(label);
    }
}
