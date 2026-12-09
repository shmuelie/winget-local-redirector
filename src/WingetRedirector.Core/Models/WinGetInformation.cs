using System.Text.Json.Serialization;

namespace WingetRedirector.Core.Models;

public sealed class ApiResponse<T>
{
    [JsonPropertyName("Data")]
    public required T Data { get; init; }

    [JsonPropertyName("ContinuationToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContinuationToken { get; init; }
}

public sealed class InformationResponseData
{
    [JsonPropertyName("SourceIdentifier")]
    public required string SourceIdentifier { get; init; }

    [JsonPropertyName("ServerSupportedVersions")]
    public required IReadOnlyList<string> ServerSupportedVersions { get; init; }

    [JsonPropertyName("UnsupportedPackageMatchFields")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnsupportedPackageMatchFields { get; init; }

    [JsonPropertyName("RequiredPackageMatchFields")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RequiredPackageMatchFields { get; init; }

    [JsonPropertyName("UnsupportedQueryParameters")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnsupportedQueryParameters { get; init; }

    [JsonPropertyName("RequiredQueryParameters")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RequiredQueryParameters { get; init; }

    [JsonPropertyName("Authentication")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceAuthenticationDto? Authentication { get; init; }
}

public sealed class SourceAuthenticationDto
{
    [JsonPropertyName("AuthenticationType")]
    public string AuthenticationType { get; init; } = "none";
}

public sealed class WinGetErrorDto
{
    [JsonPropertyName("ErrorCode")]
    public int ErrorCode { get; init; }

    [JsonPropertyName("ErrorMessage")]
    public required string ErrorMessage { get; init; }
}
