using System.Text.Json.Serialization;

namespace Redirepl.Metadata;

/// <summary>
/// Serialisation shape of the embedded command snapshot (DESIGN.md D3).
/// </summary>
/// <remarks>
/// Deliberately minimal: only the fields completion, hints and HELP actually use. Nulls are
/// omitted when writing, which keeps the checked-in file to a few hundred kilobytes.
/// </remarks>
internal sealed class CommandSnapshot
{
    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    [JsonPropertyName("since")]
    public string? Since { get; set; }

    [JsonPropertyName("group")]
    public string? Group { get; set; }

    [JsonPropertyName("complexity")]
    public string? Complexity { get; set; }

    [JsonPropertyName("arguments")]
    public List<ArgumentSnapshot>? Arguments { get; set; }

    [JsonPropertyName("subcommands")]
    public Dictionary<string, CommandSnapshot>? Subcommands { get; set; }
}

internal sealed class ArgumentSnapshot
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("display")]
    public string? Display { get; set; }

    [JsonPropertyName("token")]
    public string? Token { get; set; }

    [JsonPropertyName("optional")]
    public bool Optional { get; set; }

    [JsonPropertyName("multiple")]
    public bool Multiple { get; set; }

    [JsonPropertyName("multipleToken")]
    public bool MultipleToken { get; set; }

    [JsonPropertyName("arguments")]
    public List<ArgumentSnapshot>? Arguments { get; set; }
}

/// <summary>Source-generated serialisation, so the snapshot works under trimming and NativeAOT.</summary>
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Dictionary<string, CommandSnapshot>))]
internal sealed partial class CommandSnapshotContext : JsonSerializerContext;
