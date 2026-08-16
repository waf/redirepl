using System.Buffers;
using System.Text;
using Redirepl.Codecs;

namespace Redirepl.Tests;

/// <summary>
/// Chain application, <c>auto</c> sniffing, and the stage-failure fallback (DESIGN.md §9.1).
/// </summary>
public sealed class CodecPipelineTests
{
    private const string Json = "{\"user\":\"will\",\"tags\":[1,2,3]}";

    private static DecodeResult Decode(string spec, byte[] payload) =>
        CodecPipeline.Decode(CodecChain.Parse(spec), new ReadOnlySequence<byte>(payload));

    private static byte[] Compress(string codec, byte[] payload) =>
        CodecPipeline.ApplyTransform(CodecRegistry.Find(codec)!, payload, CodecDirection.Encode);

    private static string Text(DecodeResult result) =>
        Encoding.UTF8.GetString(result.Bytes).ReplaceLineEndings("\n");

    [Fact]
    public void An_explicit_chain_decompresses_and_pretty_prints()
    {
        byte[] compressed = Compress("gzip", Encoding.UTF8.GetBytes(Json));

        DecodeResult result = Decode("gzip,json", compressed);

        Assert.Null(result.Diagnostic);
        Assert.True(result.Verbatim);
        Assert.Equal("{\n  \"user\": \"will\",\n  \"tags\": [\n    1,\n    2,\n    3\n  ]\n}", Text(result));
    }

    [Fact]
    public void Chains_of_several_transforms_apply_in_order()
    {
        byte[] payload = Compress("base64", Compress("zstd", Encoding.UTF8.GetBytes(Json)));

        DecodeResult result = Decode("base64,zstd,json", payload);

        Assert.Null(result.Diagnostic);
        Assert.Contains("\"user\": \"will\"", Text(result));
    }

    [Fact]
    public void A_failing_transform_falls_back_to_the_previous_stage_and_explains_itself()
    {
        // Valid gzip wrapping content that is not zstd.
        byte[] payload = Compress("gzip", "not compressed at all"u8.ToArray());

        DecodeResult result = Decode("gzip,zstd", payload);

        Assert.Equal("not compressed at all", Text(result));
        Assert.False(result.Verbatim);
        Assert.NotNull(result.Diagnostic);
        Assert.Contains("decode error at stage 'zstd'", result.Diagnostic);
        Assert.Contains("showing output of previous stage", result.Diagnostic);
    }

    [Fact]
    public void A_failing_first_stage_falls_back_to_the_original_bytes()
    {
        DecodeResult result = Decode("gzip", "plain text"u8.ToArray());

        Assert.Equal("plain text", Text(result));
        Assert.Contains("decode error at stage 'gzip'", result.Diagnostic);
    }

    [Fact]
    public void Non_json_content_under_an_explicit_json_formatter_falls_back_loudly()
    {
        // DESIGN.md §9.1's worked example: zstd,json over content that is not JSON.
        byte[] payload = Compress("zstd", "this is not json"u8.ToArray());

        DecodeResult result = Decode("zstd,json", payload);

        Assert.Equal("this is not json", Text(result));
        Assert.False(result.Verbatim);
        Assert.Contains("decode error at stage 'json'", result.Diagnostic);
    }

    [Fact]
    public void The_utf8_formatter_renders_verbatim_while_raw_does_not()
    {
        Assert.True(Decode("utf8", "hello"u8.ToArray()).Verbatim);
        Assert.False(Decode("raw", "hello"u8.ToArray()).Verbatim);
    }

    [Fact]
    public void The_hex_formatter_renders_bytes_as_hex()
    {
        DecodeResult result = Decode("hex", [0xde, 0xad, 0xbe, 0xef]);

        Assert.Equal("deadbeef", Text(result));
        Assert.True(result.Verbatim);
    }

    [Fact]
    public void Auto_peels_compression_then_pretty_prints_json()
    {
        DecodeResult result = Decode("auto", Compress("gzip", Encoding.UTF8.GetBytes(Json)));

        Assert.Null(result.Diagnostic);
        Assert.True(result.Verbatim);
        Assert.Contains("\"user\": \"will\"", Text(result));
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("zstd")]
    [InlineData("lz4")]
    [InlineData("zlib")]
    public void Auto_recognises_each_sniffable_format(string codec)
    {
        DecodeResult result = Decode("auto", Compress(codec, Encoding.UTF8.GetBytes(Json)));

        Assert.Contains("\"user\": \"will\"", Text(result));
    }

    [Fact]
    public void Auto_peels_nested_compression_layers()
    {
        byte[] payload = Compress("gzip", Compress("zstd", Encoding.UTF8.GetBytes(Json)));

        DecodeResult result = Decode("auto", payload);

        Assert.Contains("\"user\": \"will\"", Text(result));
    }

    [Fact]
    public void Auto_falls_back_to_text_for_plain_content()
    {
        DecodeResult result = Decode("auto", "just some text"u8.ToArray());

        Assert.Null(result.Diagnostic);
        Assert.False(result.Verbatim);
        Assert.Equal("just some text", Text(result));
    }

    [Fact]
    public void Auto_falls_back_to_hex_for_binary_content()
    {
        DecodeResult result = Decode("auto", [0x00, 0x01, 0xfe, 0xff]);

        Assert.Null(result.Diagnostic);
        Assert.True(result.Verbatim);
        Assert.Equal("0001feff", Text(result));
    }

    [Fact]
    public void Auto_never_reports_an_error_even_when_a_guess_is_wrong()
    {
        // Starts with gzip's magic bytes but is not gzip: auto guessed, so it stays quiet.
        byte[] payload = [0x1f, 0x8b, 0x00, 0x00, 0x41, 0x42];

        DecodeResult result = Decode("auto", payload);

        Assert.Null(result.Diagnostic);
    }

    [Fact]
    public void Auto_leaves_json_that_is_already_plain_text_pretty_printed()
    {
        DecodeResult result = Decode("auto", Encoding.UTF8.GetBytes(Json));

        Assert.True(result.Verbatim);
        Assert.Contains("\n  \"user\"", Text(result));
    }

    [Fact]
    public void Auto_shows_text_when_content_merely_looks_like_json()
    {
        // Starts with '{' but is not valid JSON, so the JSON formatter declines and auto shows text.
        DecodeResult result = Decode("auto", "{not really json"u8.ToArray());

        Assert.Null(result.Diagnostic);
        Assert.False(result.Verbatim);
        Assert.Equal("{not really json", Text(result));
    }

    [Fact]
    public void An_identity_chain_leaves_the_payload_untouched()
    {
        CodecChain chain = CodecChain.Parse("raw");
        Assert.True(chain.IsIdentity);

        DecodeResult result = CodecPipeline.Decode(chain, new ReadOnlySequence<byte>("bytes"u8.ToArray()));

        Assert.Equal("bytes", Text(result));
        Assert.Null(result.Diagnostic);
    }

    [Fact]
    public void Chains_needing_the_whole_value_are_identified_for_the_streaming_path()
    {
        Assert.True(CodecPipeline.RequiresBuffering(CodecChain.Auto));
        Assert.True(CodecPipeline.RequiresBuffering(CodecChain.Parse("gzip,json")));

        // hex is an output-side encoding, so it cannot be applied while reading.
        Assert.True(CodecPipeline.RequiresBuffering(CodecChain.Parse("zstd,hex")));

        // These compose as pure streams, so a huge value never has to be buffered.
        Assert.False(CodecPipeline.RequiresBuffering(CodecChain.Parse("gzip")));
        Assert.False(CodecPipeline.RequiresBuffering(CodecChain.Parse("gzip,utf8")));
    }

    [Fact]
    public void A_streaming_wrap_decodes_without_buffering_the_value()
    {
        byte[] payload = Compress("gzip", Encoding.UTF8.GetBytes(new string('x', 512 * 1024)));

        using var source = new MemoryStream(payload);
        using Stream decoded = CodecPipeline.WrapForDecoding(CodecChain.Parse("gzip,utf8"), source);

        var output = new MemoryStream();
        decoded.CopyTo(output);

        Assert.Equal(512 * 1024, output.Length);
    }
}
