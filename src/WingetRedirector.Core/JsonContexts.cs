using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Dsc;
using WingetRedirector.Core.Inspection;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Core;

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ApiResponse<InformationResponseData>))]
[JsonSerializable(typeof(InformationResponseData))]
[JsonSerializable(typeof(ManifestSearchRequestDto))]
[JsonSerializable(typeof(ManifestSearchResultDto))]
[JsonSerializable(typeof(ManifestSingleResponseDto))]
[JsonSerializable(typeof(PackageManifestDto))]
[JsonSerializable(typeof(WinGetErrorDto))]
public sealed partial class WinGetJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Dictionary<string, InspectedArtifactMetadata>))]
internal sealed partial class CacheJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(RedirectorOptions))]
[JsonSerializable(typeof(HttpsCertificateConfig))]
[JsonSerializable(typeof(PackageMappingConfig))]
[JsonSerializable(typeof(PipelineSourceConfig))]
[JsonSerializable(typeof(FeedPackageConfig))]
[JsonSerializable(typeof(FeedSourceConfig))]
[JsonSerializable(typeof(NuGetPackageConfig))]
[JsonSerializable(typeof(NuGetSourceConfig))]
[JsonSerializable(typeof(GitHubPackageConfig))]
[JsonSerializable(typeof(GitHubSourceConfig))]
[JsonSerializable(typeof(List<PackageMappingConfig>))]
[JsonSerializable(typeof(List<PipelineSourceConfig>))]
[JsonSerializable(typeof(List<FeedPackageConfig>))]
[JsonSerializable(typeof(List<FeedSourceConfig>))]
[JsonSerializable(typeof(List<NuGetPackageConfig>))]
[JsonSerializable(typeof(List<NuGetSourceConfig>))]
[JsonSerializable(typeof(List<GitHubPackageConfig>))]
[JsonSerializable(typeof(List<GitHubSourceConfig>))]
[JsonSerializable(typeof(InstallerMappingConfig))]
[JsonSerializable(typeof(FeedInstallerMappingConfig))]
[JsonSerializable(typeof(GitHubInstallerMappingConfig))]
[JsonSerializable(typeof(NestedInstallerFileConfig))]
[JsonSerializable(typeof(DscSettingsResource))]
[JsonSerializable(typeof(DscConfigResource))]
[JsonSerializable(typeof(DscPackageResource))]
[JsonSerializable(typeof(DscPipelineSourceResource))]
[JsonSerializable(typeof(DscFeedPackageResource))]
[JsonSerializable(typeof(DscFeedSourceResource))]
[JsonSerializable(typeof(DscNuGetPackageResource))]
[JsonSerializable(typeof(DscNuGetSourceResource))]
[JsonSerializable(typeof(DscGitHubPackageResource))]
[JsonSerializable(typeof(DscGitHubSourceResource))]
[JsonSerializable(typeof(DscStartupResource))]
[JsonSerializable(typeof(WinGetSourceExportDto))]
[JsonSerializable(typeof(WinGetSourceStatusOutput))]
[JsonSerializable(typeof(StartupTaskStatusOutput))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonNode))]
public sealed partial class DscJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RedirectorOptions))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonNode))]
internal sealed partial class DscIndentedJsonContext : JsonSerializerContext;

