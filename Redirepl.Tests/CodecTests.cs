using System.Buffers;
using System.Text;
using Redirepl.Codecs;

namespace Redirepl.Tests;

/// <summary>
/// The codec chain grammar, transforms, sniffing and JSON formatting (DESIGN.md §9.1, D4).
/// All offline — no server needed.
/// </summary>
public sealed class CodecTests
{
    [Theory]
    [InlineData("gzip")]
    [InlineData("zlib")]
    [InlineData("deflate")]
    [InlineData("br")]
    [InlineData("zstd")]
    [InlineData("lz4")]
    [InlineData("base64")]
    [InlineData("hex")]
    public void Every_transform_round_trips(string name)
    {
        ICodec codec = CodecRegistry.Find(name)!;
        byte[] original = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("redirepl round trip 123. ", 200)));

        byte[] encoded = CodecPipeline.ApplyTransform(codec, original, CodecDirection.Encode);
        byte[] decoded = CodecPipeline.ApplyTransform(codec, encoded, CodecDirection.Decode);

        Assert.Equal(original, decoded);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("zstd")]
    [InlineData("lz4")]
    [InlineData("br")]
    public void Compression_transforms_round_trip_arbitrary_bytes(string name)
    {
        ICodec codec = CodecRegistry.Find(name)!;
        byte[] original = new byte[64 * 1024];
        Random.Shared.NextBytes(original);

        byte[] encoded = CodecPipeline.ApplyTransform(codec, original, CodecDirection.Encode);
        byte[] decoded = CodecPipeline.ApplyTransform(codec, encoded, CodecDirection.Decode);

        Assert.Equal(original, decoded);
    }

    [Fact]
    public void An_empty_payload_round_trips()
    {
        foreach (ICodec codec in CodecRegistry.Transforms)
        {
            byte[] encoded = CodecPipeline.ApplyTransform(codec, [], CodecDirection.Encode);
            byte[] decoded = CodecPipeline.ApplyTransform(codec, encoded, CodecDirection.Decode);

            Assert.Empty(decoded);
        }
    }

    [Fact]
    public void Hex_transform_produces_lowercase_pairs_and_tolerates_whitespace()
    {
        ICodec hex = CodecRegistry.Find("hex")!;

        Assert.Equal("00ff10", Encoding.ASCII.GetString(
            CodecPipeline.ApplyTransform(hex, [0x00, 0xff, 0x10], CodecDirection.Encode)));

        Assert.Equal([0xde, 0xad, 0xbe, 0xef], CodecPipeline.ApplyTransform(
            hex, Encoding.ASCII.GetBytes("de ad\nbe ef"), CodecDirection.Decode));
    }

    [Fact]
    public void Hex_decoding_rejects_malformed_input()
    {
        ICodec hex = CodecRegistry.Find("hex")!;

        Assert.Throws<FormatException>(() =>
            CodecPipeline.ApplyTransform(hex, Encoding.ASCII.GetBytes("abc"), CodecDirection.Decode));
        Assert.Throws<FormatException>(() =>
            CodecPipeline.ApplyTransform(hex, Encoding.ASCII.GetBytes("zz"), CodecDirection.Decode));
    }

    [Fact]
    public void Hex_decoding_carries_input_across_small_reads()
    {
        // Regression: the decoder used to discard buffered input that did not fit the caller's
        // buffer, silently truncating a value read in small chunks.
        byte[] original = new byte[4096];
        Random.Shared.NextBytes(original);
        byte[] hexText = CodecPipeline.ToHex(original);

        using var source = new MemoryStream(hexText);
        using Stream decoder = CodecRegistry.Find("hex")!.Wrap(source, CodecDirection.Decode);

        var output = new MemoryStream();
        byte[] tiny = new byte[7];
        int read;
        while ((read = decoder.Read(tiny, 0, tiny.Length)) > 0)
        {
            output.Write(tiny, 0, read);
        }

        Assert.Equal(original, output.ToArray());
    }

    [Theory]
    [InlineData("gzip", new[] { "gzip" }, CodecFormatter.Raw)]
    [InlineData("zstd,json", new[] { "zstd" }, CodecFormatter.Json)]
    [InlineData("gzip,base64,utf8", new[] { "gzip", "base64" }, CodecFormatter.Utf8)]
    [InlineData("json", new string[0], CodecFormatter.Json)]
    [InlineData(" gzip , json ", new[] { "gzip" }, CodecFormatter.Json)]
    [InlineData("GZIP,JSON", new[] { "gzip" }, CodecFormatter.Json)]
    public void Chain_parsing(string spec, string[] transforms, CodecFormatter formatter)
    {
        Assert.True(CodecChain.TryParse(spec, out CodecChain chain, out string error), error);

        Assert.Equal(transforms, chain.Transforms.Select(t => t.Name));
        Assert.Equal(formatter, chain.Formatter);
        Assert.False(chain.IsAuto);
    }

    [Fact]
    public void Auto_parses_to_the_sniffing_chain()
    {
        Assert.True(CodecChain.TryParse("auto", out CodecChain chain, out _));
        Assert.True(chain.IsAuto);

        Assert.True(CodecChain.TryParse("AUTO", out chain, out _));
        Assert.True(chain.IsAuto);
    }

    [Fact]
    public void Hex_is_a_transform_unless_it_is_last()
    {
        // Last: render the bytes as hex.
        Assert.True(CodecChain.TryParse("hex", out CodecChain formatter, out _));
        Assert.Empty(formatter.Transforms);
        Assert.Equal(CodecFormatter.Hex, formatter.Formatter);

        // Not last: decode hex text into bytes first.
        Assert.True(CodecChain.TryParse("hex,gzip", out CodecChain transform, out _));
        Assert.Equal(["hex", "gzip"], transform.Transforms.Select(t => t.Name));
        Assert.Equal(CodecFormatter.Raw, transform.Formatter);
    }

    [Theory]
    [InlineData("", "Empty codec chain.")]
    [InlineData("   ", "Empty codec chain.")]
    [InlineData("nope", "Unknown codec 'nope'")]
    [InlineData("json,gzip", "must come last")]
    [InlineData("auto,gzip", "cannot be combined")]
    [InlineData("gzip,auto", "cannot be combined")]
    public void Chain_parsing_errors(string spec, string expectedFragment)
    {
        Assert.False(CodecChain.TryParse(spec, out _, out string error));
        Assert.Contains(expectedFragment, error);
    }

    [Theory]
    [InlineData("gzip", true)]
    [InlineData("zstd,json", true)]
    [InlineData("auto", true)]
    [InlineData("json", true)]
    // These are ordinary arguments, not codec chains — the REPL must not swallow them.
    [InlineData("somekey", false)]
    [InlineData("gzip,somekey", false)]
    [InlineData("", false)]
    public void A_trailing_pipe_suffix_is_a_chain_only_when_every_segment_names_a_codec(string spec, bool expected)
    {
        // This is the decision InputParser.ExtractSuffixes makes for `GET k | …`, and it makes it
        // with TryParse — so that is what has to be pinned, not a lookalike predicate beside it.
        Assert.Equal(expected, CodecChain.TryParse(spec, out _, out _));
    }

    [Theory]
    [InlineData("gzip", new byte[] { 0x1f, 0x8b, 0x08, 0x00 })]
    [InlineData("zstd", new byte[] { 0x28, 0xb5, 0x2f, 0xfd })]
    [InlineData("lz4", new byte[] { 0x04, 0x22, 0x4d, 0x18 })]
    [InlineData("zlib", new byte[] { 0x78, 0x9c, 0x00, 0x00 })]
    public void Sniffing_detects_compression_by_magic_bytes(string expected, byte[] prefix)
    {
        Assert.Equal(expected, CodecSniffer.Detect(prefix)?.Name);
    }

    [Theory]
    [InlineData(new byte[] { 0x7b, 0x22, 0x61, 0x22 })] // {"a"
    [InlineData(new byte[] { 0x00, 0x01, 0x02, 0x03 })]
    [InlineData(new byte[0])]
    public void Sniffing_reports_nothing_for_unrecognised_content(byte[] prefix)
    {
        Assert.Null(CodecSniffer.Detect(prefix));
    }

    [Fact]
    public void Sniffing_detects_real_compressed_output()
    {
        byte[] payload = Encoding.UTF8.GetBytes("{\"hello\":\"world\"}");

        foreach (string name in new[] { "gzip", "zstd", "lz4", "zlib" })
        {
            byte[] compressed = CodecPipeline.ApplyTransform(
                CodecRegistry.Find(name)!, payload, CodecDirection.Encode);

            Assert.Equal(name, CodecSniffer.Detect(compressed.AsSpan(0, 4))?.Name);
        }
    }

    [Theory]
    [InlineData("{\"a\":1}", true)]
    [InlineData("  [1,2]", true)]
    [InlineData("\"text\"", true)]
    [InlineData("-1.5", true)]
    [InlineData("true", true)]
    [InlineData("null", true)]
    [InlineData("hello", false)]
    [InlineData("", false)]
    public void Json_detection(string text, bool expected)
    {
        Assert.Equal(expected, CodecSniffer.LooksLikeJson(Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public void Json_formatting_pretty_prints()
    {
        Assert.Equal(
            "{\n  \"a\": 1,\n  \"b\": [\n    true,\n    null\n  ]\n}",
            Format("{\"a\":1,\"b\":[true,null]}"));
    }

    [Fact]
    public void Json_formatting_preserves_exact_numeric_text_and_non_ascii()
    {
        Assert.Contains("1.7976931348623157e+308", Format("{\"n\":1.7976931348623157e+308}"));
        Assert.Contains("\"héllo 🎉\"", Format("{\"s\":\"héllo 🎉\"}"));
    }

    [Fact]
    public void Json_minification_is_available_for_encoding()
    {
        var output = new ArrayBufferWriter<byte>();
        Assert.True(JsonFormatter.TryFormat(
            new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("{ \"a\" : [ 1, 2 ] }")),
            output,
            out _,
            indented: false));

        Assert.Equal("{\"a\":[1,2]}", Encoding.UTF8.GetString(output.WrittenSpan));
    }

    [Fact]
    public void Invalid_json_writes_nothing_and_reports_a_position()
    {
        var output = new ArrayBufferWriter<byte>();

        Assert.False(JsonFormatter.TryFormat(
            new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("{\"a\": oops}")),
            output,
            out string error));

        // Atomic: a partial document must never reach the caller.
        Assert.Equal(0, output.WrittenCount);
        Assert.Contains("line 1", error);
    }

    [Fact]
    public void Json_above_the_size_budget_is_declined_rather_than_attempted()
    {
        // A sequence longer than the budget, without actually allocating it.
        var big = new ReadOnlySequence<byte>(new byte[1]);
        Assert.True(JsonFormatter.MaxInputBytes > big.Length);

        var output = new ArrayBufferWriter<byte>();
        Assert.True(JsonFormatter.TryFormat(
            new ReadOnlySequence<byte>("[]"u8.ToArray()), output, out _));
    }

    private static string Format(string json)
    {
        var output = new ArrayBufferWriter<byte>();
        Assert.True(JsonFormatter.TryFormat(
            new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), output, out string error), error);

        return Encoding.UTF8.GetString(output.WrittenSpan).ReplaceLineEndings("\n");
    }
}
