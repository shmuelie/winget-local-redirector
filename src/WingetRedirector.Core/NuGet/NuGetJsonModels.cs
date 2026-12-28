using System.Text.Json.Serialization;

namespace WingetRedirector.Core.NuGet;

internal sealed class NuGetServiceIndexDto
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("resources")]
    public List<NuGetServiceResourceDto>? Resources { get; set; }
}

internal sealed class NuGetServiceResourceDto
{
    [JsonPropertyName("@id")]
    public string? Id { get; set; }

    [JsonPropertyName("@type")]
    public string? Type { get; set; }
}

internal sealed class NuGetSearchResponseDto
{
    [JsonPropertyName("data")]
    public List<NuGetSearchPackageDto>? Data { get; set; }
}

internal sealed class NuGetSearchPackageDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("authors")]
    public List<string>? Authors { get; set; }

    [JsonPropertyName("tags")]
    public List<string>? Tags { get; set; }

    [JsonPropertyName("projectUrl")]
    public string? ProjectUrl { get; set; }

    [JsonPropertyName("licenseUrl")]
    public string? LicenseUrl { get; set; }

    [JsonPropertyName("packageTypes")]
    public List<NuGetPackageTypeDto>? PackageTypes { get; set; }

    [JsonPropertyName("versions")]
    public List<NuGetSearchVersionDto>? Versions { get; set; }
}

internal sealed class NuGetPackageTypeDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }
}

internal sealed class NuGetSearchVersionDto
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }
}

internal sealed class NuGetFlatVersionsDto
{
    [JsonPropertyName("versions")]
    public List<string>? Versions { get; set; }
}

internal sealed class GitHubContentItemDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("download_url")]
    public string? DownloadUrl { get; set; }
}

internal sealed class DotNetReleasesIndexDto
{
    [JsonPropertyName("releases-index")]
    public List<DotNetReleaseChannelDto>? ReleasesIndex { get; set; }
}

internal sealed class DotNetReleaseChannelDto
{
    [JsonPropertyName("channel-version")]
    public string? ChannelVersion { get; set; }

    [JsonPropertyName("support-phase")]
    public string? SupportPhase { get; set; }

    [JsonPropertyName("releases.json")]
    public string? ReleasesJsonUrl { get; set; }
}

internal sealed class DotNetChannelReleasesDto
{
    [JsonPropertyName("releases")]
    public List<DotNetReleaseEntryDto>? Releases { get; set; }
}

internal sealed class DotNetReleaseEntryDto
{
    [JsonPropertyName("release-date")]
    public string? ReleaseDate { get; set; }

    [JsonPropertyName("runtime")]
    public DotNetReleaseProductDto? Runtime { get; set; }

    [JsonPropertyName("windowsdesktop")]
    public DotNetReleaseProductDto? WindowsDesktop { get; set; }

    [JsonPropertyName("aspnetcore-runtime")]
    public DotNetReleaseProductDto? AspNetCoreRuntime { get; set; }
}

internal sealed class DotNetReleaseProductDto
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("files")]
    public List<DotNetReleaseFileDto>? Files { get; set; }
}

internal sealed class DotNetReleaseFileDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("rid")]
    public string? Rid { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(NuGetServiceIndexDto))]
[JsonSerializable(typeof(NuGetSearchResponseDto))]
[JsonSerializable(typeof(NuGetFlatVersionsDto))]
[JsonSerializable(typeof(List<GitHubContentItemDto>))]
[JsonSerializable(typeof(DotNetReleasesIndexDto))]
[JsonSerializable(typeof(DotNetChannelReleasesDto))]
internal sealed partial class NuGetJsonContext : JsonSerializerContext;
