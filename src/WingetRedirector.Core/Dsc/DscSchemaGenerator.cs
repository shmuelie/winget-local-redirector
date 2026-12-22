using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;

namespace WingetRedirector.Core.Dsc;

public static class DscSchemaGenerator
{
    private const string SchemaDialect = "https://json-schema.org/draft/2020-12/schema";

    private static readonly Dictionary<string, string> PropertyDescriptions = new(StringComparer.Ordinal)
    {
        ["ConfigPath"] = "Optional path to appsettings.json. Defaults to %APPDATA%\\winget-local-redirector\\appsettings.json.",
        ["_exist"] = "Indicates whether the resource instance should exist.",
        ["_inDesiredState"] = "Indicates whether the resource instance is in the desired state.",
        ["SourceIdentifier"] = "WinGet REST Source identifier returned by /information (minimum 3 characters).",
        ["Port"] = "Loopback HTTPS listen port (1-65535).",
        ["DefaultOrganization"] = "Default Azure DevOps organization HTTPS URI (e.g., https://dev.azure.com/myorg/).",
        ["DefaultTenantId"] = "Default Microsoft Entra tenant ID or 'organizations'.",
        ["BuildsPerPackage"] = "Default number of recent succeeded builds to expose per configured package.",
        ["MetadataCacheTtlSeconds"] = "Metadata cache time-to-live in seconds (0 or greater).",
        ["MaxInspectedCacheEntries"] = "Maximum number of inspected artifact metadata entries retained in the local cache.",
        ["CallerHeaderSecret"] = "Optional shared secret expected in the Windows-Package-Manager header and used to sign download URLs.",
        ["RequireBranchFilter"] = "When true, every Packages and PipelineSources entry must specify a Branch filter.",
        ["MetadataCachePath"] = "Path to the local JSON metadata/hash cache file.",
        ["Packages"] = "Explicit Azure Pipelines build artifact package mappings.",
        ["PipelineSources"] = "Auto-discovered multi-package Azure Pipelines manifest sources.",
        ["FeedPackages"] = "Explicit Azure Artifacts feed package mappings.",
        ["FeedSources"] = "Auto-discovered Azure Artifacts feed sources.",
        ["GitHubPackages"] = "Explicit GitHub Releases package mappings.",
        ["GitHubSources"] = "Auto-discovered GitHub Releases repository sources.",
        ["Repository"] = "GitHub repository in 'owner/repo' format.",
        ["ApiBaseUrl"] = "Optional GitHub API base HTTPS URI (defaults to https://api.github.com/).",
        ["TokenEnvironmentVariable"] = "Optional environment variable name containing a GitHub token.",
        ["UseGhCliAuth"] = "When true, falls back to 'gh auth token' when no token environment variable is set.",
        ["TagPattern"] = "Optional glob filter for GitHub Release tag names (e.g., 'v*').",
        ["ExcludeTagPattern"] = "Optional glob exclusion filter for GitHub Release tag names.",
        ["TagRegex"] = "Optional regular expression filter applied to GitHub Release tag names.",
        ["ReleaseNamePattern"] = "Optional glob filter for GitHub Release Name values.",
        ["TargetBranch"] = "Optional exact/glob filter for GitHub Release target_commitish branch values.",
        ["ReleasesCount"] = "Maximum number of GitHub Releases to expose.",
        ["ManifestAssetPattern"] = "Optional glob matching release-attached WinGet YAML/JSON manifest assets.",
        ["ExcludedPackageIdentifiers"] = "Optional blocklist of PackageIdentifier glob patterns excluded from auto-discovery.",
        ["PackageNamePattern"] = "Optional glob filter applied to Azure Artifacts feed package names during discovery.",
        ["VersionPattern"] = "Optional glob filter applied to discovered feed version strings.",
        ["ExcludeVersionPattern"] = "Optional glob exclusion filter applied to discovered feed version strings.",
        ["VersionFilterRegex"] = "Optional regular expression filter applied to discovered feed version strings.",
        ["PackageIdentifier"] = "Unique WinGet package identifier (e.g., Contoso.MyApp).",
        ["Project"] = "Azure DevOps project name.",
        ["DefinitionId"] = "Azure Pipelines build definition ID.",
        ["BuildTags"] = "Optional list of Azure Pipelines build tags that a build must carry.",
        ["BuildReasons"] = "Optional list of Azure Pipelines build reasons to include.",
        ["BuildResults"] = "Optional list of completed Azure Pipelines build results to include (defaults to Succeeded).",
        ["BuildNumberPattern"] = "Optional glob filter matched against Azure Pipelines build numbers.",
        ["BuildNumberRegex"] = "Optional regular expression filter matched against Azure Pipelines build numbers.",
        ["RequiredStages"] = "Optional list of Azure Pipelines stage identifiers or names that must complete successfully.",
        ["AllowStageWarnings"] = "When true, RequiredStages also accepts stages completing with result 'succeededWithIssues'.",
        ["ManifestArtifactName"] = "Azure Pipelines artifact name containing WinGet YAML/JSON manifests.",
        ["ManifestRootPath"] = "Root folder path inside the manifest artifact (default '/').",
        ["Feed"] = "Azure Artifacts feed name (optionally with '@view' suffix).",
        ["FeedPackageName"] = "Package name inside the Azure Artifacts feed.",
        ["Protocol"] = "Azure Artifacts feed protocol (Auto, NuGet, Npm, PyPi, or Cargo).",
    };

    public static JsonObject GenerateSchema<T>(
        JsonTypeInfo<T> typeInfo,
        string title,
        string description,
        IReadOnlyList<string>? requiredKeys = null)
    {
        var exporterOptions = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (context, schema) =>
            {
                if (schema is not JsonObject obj)
                {
                    return schema;
                }

                if (obj["type"] is JsonValue typeVal
                    && typeVal.TryGetValue(out string? typeStr)
                    && string.Equals(typeStr, "object", StringComparison.Ordinal))
                {
                    obj["additionalProperties"] = false;
                }
                else if (obj["type"] is JsonArray typeArr
                    && typeArr.Any(n => n is JsonValue v && v.TryGetValue(out string? s) && s == "object"))
                {
                    obj["additionalProperties"] = false;
                }

                string? propName = context.PropertyInfo?.Name;
                if (propName is not null)
                {
                    if (PropertyDescriptions.TryGetValue(propName, out string? propDesc))
                    {
                        obj["description"] = propDesc;
                    }

                    ApplyPropertyConstraints(propName, obj);
                }

                return obj;
            },
        };

        JsonNode exported = JsonSchemaExporter.GetJsonSchemaAsNode(typeInfo, exporterOptions);
        JsonObject root = exported as JsonObject ?? new JsonObject();

        // Build root with $schema, title, description first for readable output.
        var ordered = new JsonObject
        {
            ["$schema"] = SchemaDialect,
            ["title"] = title,
            ["description"] = description,
        };

        foreach (KeyValuePair<string, JsonNode?> kvp in root)
        {
            if (kvp.Key is "$schema" or "title" or "description")
            {
                continue;
            }

            ordered[kvp.Key] = kvp.Value?.DeepClone();
        }

        ordered["additionalProperties"] = false;

        if (requiredKeys is { Count: > 0 })
        {
            var reqArr = new JsonArray();
            foreach (string key in requiredKeys)
            {
                reqArr.Add((JsonNode?)JsonValue.Create(key));
            }

            ordered["required"] = reqArr;
        }
        else
        {
            ordered.Remove("required");
        }

        return ordered;
    }

    private static void ApplyPropertyConstraints(string propName, JsonObject obj)
    {
        switch (propName)
        {
            case "_exist":
                obj["type"] = "boolean";
                obj["default"] = true;
                break;
            case "_inDesiredState":
                obj["type"] = "boolean";
                obj["readOnly"] = true;
                break;
            case "SourceIdentifier":
                obj["type"] = "string";
                obj["minLength"] = 3;
                break;
            case "DefaultOrganization":
            case "DefaultTenantId":
            case "MetadataCachePath":
                obj["type"] = "string";
                break;
            case "RequireBranchFilter":
                obj["type"] = "boolean";
                break;
            case "Port":
                obj["type"] = "integer";
                obj["minimum"] = 1;
                obj["maximum"] = 65535;
                break;
            case "BuildsPerPackage":
            case "MaxInspectedCacheEntries":
                obj["type"] = "integer";
                obj["minimum"] = 1;
                break;
            case "DefinitionId":
            case "BuildsCount":
            case "VersionsCount":
            case "ReleasesCount":
            case "MaxPackages":
                obj["minimum"] = 1;
                break;
            case "Repository":
                obj["pattern"] = "^[^/\\s]+/[^/\\s]+$";
                break;
            case "MetadataCacheTtlSeconds":
                obj["type"] = "integer";
                obj["minimum"] = 0;
                break;
        }
    }
}
