using System.Text.Json;
using System.Text.Json.Serialization;

namespace EarthStream.Core.Packs;

/// <summary>The contents of a layer's <c>layer.json</c> (format.md §3).</summary>
public sealed record LayerInfo
{
    public const string FileName = "layer.json";
    public const string FormatRgba8Deflate = "rgba8-deflate";

    [JsonPropertyName("name")] public string Name { get; init; } = "";
    /// <summary><c>albedo</c>, <c>night</c> or <c>water</c>.</summary>
    [JsonPropertyName("kind"), JsonRequired] public string Kind { get; init; } = "albedo";
    [JsonPropertyName("format")] public string Format { get; init; } = FormatRgba8Deflate;
    [JsonPropertyName("pageSize")] public int PageSize { get; init; } = PageLayout.PageSize;
    [JsonPropertyName("gutter")] public int Gutter { get; init; } = PageLayout.Gutter;
    // Required: a missing level range would otherwise read as 0..0 and silently expose only L0.
    [JsonPropertyName("minLevel"), JsonRequired] public int MinLevel { get; init; }
    [JsonPropertyName("maxLevel"), JsonRequired] public int MaxLevel { get; init; }
    /// <summary>Higher wins where layers overlap (Starbase 100, global 10).</summary>
    [JsonPropertyName("priority")] public int Priority { get; init; }
    [JsonPropertyName("attribution")] public string? Attribution { get; init; }
    [JsonPropertyName("licence")] public string? Licence { get; init; }
    [JsonPropertyName("source")] public string[]? Source { get; init; }
    [JsonPropertyName("built")] public string? Built { get; init; }
    [JsonPropertyName("builderVersion")] public string? BuilderVersion { get; init; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The layer kinds format.md §3 defines.</summary>
    public static readonly IReadOnlyList<string> Kinds = ["albedo", "night", "water"];

    /// <summary>Parses <c>layer.json</c>. Throws <see cref="InvalidDataException"/> if it is not valid JSON or lacks a required field.</summary>
    public static LayerInfo Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<LayerInfo>(json, JsonOptions) ?? throw new InvalidDataException("layer.json is empty");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"layer.json is invalid: {ex.Message}", ex);
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Throws if this runtime cannot read the layer. Called on open so a bad layer fails loudly, once.</summary>
    public void Validate()
    {
        if (PageSize != PageLayout.PageSize || Gutter != PageLayout.Gutter)
            throw new NotSupportedException($"layer '{Name}': pageSize {PageSize}/gutter {Gutter}, expected {PageLayout.PageSize}/{PageLayout.Gutter}");
        if (Format != FormatRgba8Deflate)
            throw new NotSupportedException($"layer '{Name}': format '{Format}' is not supported (v0 reads '{FormatRgba8Deflate}')");
        if (!Kinds.Contains(Kind))
            throw new InvalidDataException($"layer '{Name}': kind '{Kind}' is not one of {string.Join(", ", Kinds)}");
        if (MinLevel < 0 || MaxLevel > PageLayout.MaxLevel || MinLevel > MaxLevel)
            throw new InvalidDataException($"layer '{Name}': bad level range {MinLevel}..{MaxLevel}");
    }
}
