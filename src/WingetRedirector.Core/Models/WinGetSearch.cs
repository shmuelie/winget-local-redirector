using System.Text.Json.Serialization;

namespace WingetRedirector.Core.Models;

public sealed class ManifestSearchRequestDto
{
    [JsonPropertyName("MaximumResults")]
    public int? MaximumResults { get; init; }

    [JsonPropertyName("FetchAllManifests")]
    public bool? FetchAllManifests { get; init; }

    [JsonPropertyName("Query")]
    public SearchRequestMatchDto? Query { get; init; }

    [JsonPropertyName("Inclusions")]
    public List<SearchRequestPackageMatchFilterDto>? Inclusions { get; init; }

    [JsonPropertyName("Filters")]
    public List<SearchRequestPackageMatchFilterDto>? Filters { get; init; }
}

public sealed class SearchRequestMatchDto
{
    [JsonPropertyName("KeyWord")]
    public string? KeyWord { get; init; }

    [JsonPropertyName("MatchType")]
    public string? MatchType { get; init; }
}

public sealed class SearchRequestPackageMatchFilterDto
{
    [JsonPropertyName("PackageMatchField")]
    public string? PackageMatchField { get; init; }

    [JsonPropertyName("RequestMatch")]
    public SearchRequestMatchDto? RequestMatch { get; init; }
}

public sealed class ManifestSearchResultDto
{
    [JsonPropertyName("Data")]
    public required IReadOnlyList<ManifestSearchResponseItemDto> Data { get; init; }

    [JsonPropertyName("ContinuationToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContinuationToken { get; init; }

    [JsonPropertyName("RequiredPackageMatchFields")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RequiredPackageMatchFields { get; init; }

    [JsonPropertyName("UnsupportedPackageMatchFields")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnsupportedPackageMatchFields { get; init; }
}

public sealed class ManifestSearchResponseItemDto
{
    [JsonPropertyName("PackageIdentifier")]
    public required string PackageIdentifier { get; init; }

    [JsonPropertyName("PackageName")]
    public required string PackageName { get; init; }

    [JsonPropertyName("Publisher")]
    public required string Publisher { get; init; }

    [JsonPropertyName("Versions")]
    public required IReadOnlyList<ManifestSearchVersionDto> Versions { get; init; }
}

public sealed class ManifestSearchVersionDto
{
    [JsonPropertyName("PackageVersion")]
    public required string PackageVersion { get; init; }

    [JsonPropertyName("Channel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Channel { get; init; }

    [JsonPropertyName("PackageFamilyNames")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? PackageFamilyNames { get; init; }

    [JsonPropertyName("ProductCodes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ProductCodes { get; init; }

    [JsonPropertyName("AppsAndFeaturesEntryVersions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AppsAndFeaturesEntryVersions { get; init; }

    [JsonPropertyName("UpgradeCodes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UpgradeCodes { get; init; }
}
