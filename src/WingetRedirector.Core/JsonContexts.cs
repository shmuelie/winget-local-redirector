using System.Text.Json.Serialization;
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
