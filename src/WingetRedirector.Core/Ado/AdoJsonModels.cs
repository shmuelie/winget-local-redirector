using System.Text.Json.Serialization;

namespace WingetRedirector.Core.Ado;

internal sealed class AdoBuildsResponse
{
    [JsonPropertyName("value")]
    public List<AdoBuildDto>? Value { get; set; }
}

internal sealed class AdoBuildDto
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("buildNumber")]
    public string? BuildNumber { get; set; }

    [JsonPropertyName("finishTime")]
    public DateTime? FinishTime { get; set; }

    [JsonPropertyName("sourceBranch")]
    public string? SourceBranch { get; set; }
}

internal sealed class AdoTimelineResponse
{
    [JsonPropertyName("records")]
    public List<AdoTimelineRecordDto>? Records { get; set; }
}

internal sealed class AdoTimelineRecordDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("identifier")]
    public string? Identifier { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("result")]
    public string? Result { get; set; }
}

internal sealed class AdoArtifactsListResponse
{
    [JsonPropertyName("value")]
    public List<AdoArtifactDto>? Value { get; set; }
}

internal sealed class AdoArtifactDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("resource")]
    public AdoArtifactResourceDto? Resource { get; set; }
}

internal sealed class AdoArtifactResourceDto
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("data")]
    public string? Data { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("downloadUrl")]
    public string? DownloadUrl { get; set; }
}

internal sealed class AdoBuildArtifactFilesResponse
{
    [JsonPropertyName("items")]
    public List<AdoBuildArtifactFileDto>? Items { get; set; }
}

internal sealed class AdoBuildArtifactFileDto
{
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("blob")]
    public AdoBuildArtifactFileBlobDto? Blob { get; set; }
}

internal sealed class AdoBuildArtifactFileBlobDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AdoBuildsResponse))]
[JsonSerializable(typeof(AdoTimelineResponse))]
[JsonSerializable(typeof(AdoArtifactsListResponse))]
[JsonSerializable(typeof(AdoArtifactDto))]
[JsonSerializable(typeof(AdoBuildArtifactFilesResponse))]
internal sealed partial class AdoJsonContext : JsonSerializerContext;
