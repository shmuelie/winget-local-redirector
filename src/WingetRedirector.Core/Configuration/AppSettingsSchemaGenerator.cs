using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Core.Configuration;

public static class AppSettingsSchemaGenerator
{
    public const string SchemaDialect = "https://json-schema.org/draft/2020-12/schema";
    public const string CanonicalSchemaUri = "https://raw.githubusercontent.com/shmuelie/winget-local-redirector/main/schemas/appsettings.schema.json";

    private static readonly Dictionary<string, string> PropertyDescriptions = new(StringComparer.Ordinal)
    {
        ["SourceIdentifier"] = "WinGet REST Source identifier returned by /information (minimum 3 characters).",
        ["Port"] = "Loopback HTTPS listen port (1-65535).",
        ["DefaultOrganization"] = "Default Azure DevOps organization HTTPS URI (e.g., https://dev.azure.com/myorg/).",
        ["DefaultTenantId"] = "Default Microsoft Entra tenant ID or 'organizations'.",
        ["BuildsPerPackage"] = "Default number of recent succeeded builds/versions/releases to expose per configured package.",
        ["MetadataCacheTtlSeconds"] = "Discovery metadata cache time-to-live in seconds (0 or greater).",
        ["MaxInspectedCacheEntries"] = "Maximum number of inspected artifact metadata entries retained in the local cache.",
        ["CallerHeaderSecret"] = "Optional shared secret expected in the Windows-Package-Manager header and used to sign download URLs.",
        ["RequireBranchFilter"] = "When true, every Packages and PipelineSources entry must specify a Branch filter.",
        ["MetadataCachePath"] = "Path to the local JSON metadata/hash cache file.",
        ["HttpsCertificate"] = "Optional custom localhost HTTPS certificate configuration (Windows certificate store thumbprint/subject, PFX file, or PEM certificate + key pair). Overrides Kestrel:Certificates:Default and the ASP.NET Core dev certificate.",
        ["Thumbprint"] = "SHA-1 (40 hex chars) or SHA-256 (64 hex chars) certificate thumbprint to locate in the Windows certificate store.",
        ["Subject"] = "Certificate subject CN or DNS SAN (for example 'localhost') to locate in the Windows certificate store.",
        ["Store"] = "Windows certificate store name (default 'My').",
        ["Location"] = "Windows certificate store location ('CurrentUser' or 'LocalMachine'; default 'CurrentUser').",
        ["Path"] = "Path to a PFX/PKCS#12 (.pfx/.p12) or PEM (.pem/.crt) certificate file (environment variables are expanded).",
        ["KeyPath"] = "Path to the PEM private key file (.key/.pem) when Path points to a PEM certificate.",
        ["PasswordEnvironmentVariable"] = "Optional environment variable name containing the password for an encrypted PFX or PEM private key (no plaintext passwords in config).",
        ["AllowInvalid"] = "When true, allows a custom certificate whose chain is not trusted by Windows Root (expired certificates or missing private keys are still rejected).",
        ["Packages"] = "Explicit Azure Pipelines build artifact package mappings.",
        ["PipelineSources"] = "Auto-discovered multi-package Azure Pipelines manifest sources.",
        ["FeedPackages"] = "Explicit Azure Artifacts feed package mappings.",
        ["FeedSources"] = "Auto-discovered Azure Artifacts feed sources.",
        ["NuGetPackages"] = "Explicit generic NuGet v3 feed package mappings (nuget.org, GitHub Packages, private NuGet v3 feeds).",
        ["NuGetSources"] = "Auto-discovered generic NuGet v3 feed sources.",
        ["GitHubPackages"] = "Explicit GitHub Releases package mappings.",
        ["GitHubSources"] = "Auto-discovered GitHub Releases repository sources.",
        ["PackageIdentifier"] = "Unique WinGet package identifier (e.g., Contoso.MyApp).",
        ["Organization"] = "Optional Azure DevOps organization HTTPS URI overriding DefaultOrganization.",
        ["TenantId"] = "Optional Microsoft Entra tenant ID overriding DefaultTenantId.",
        ["Project"] = "Azure DevOps project name.",
        ["DefinitionId"] = "Azure Pipelines build definition ID (> 0).",
        ["Branch"] = "Optional Git branch ref filter (e.g., refs/heads/main).",
        ["BuildTags"] = "Optional Azure Pipelines build tags; only builds containing all tags are returned.",
        ["BuildReasons"] = "Optional Azure Pipelines build reasons used as reasonFilter.",
        ["BuildResults"] = "Optional Azure Pipelines build results used as resultFilter (statusFilter=completed).",
        ["BuildNumberPattern"] = "Optional build number glob matched with FileSystemName.MatchesSimpleExpression.",
        ["BuildNumberRegex"] = "Optional build number regular expression matched client-side.",
        ["RequiredStages"] = "Optional stage names/identifiers that must be completed successfully in the build timeline.",
        ["AllowStageWarnings"] = "When true, required stages may complete with succeededWithIssues.",
        ["Channel"] = "Optional WinGet channel filter.",
        ["BuildsCount"] = "Optional per-package override for BuildsPerPackage.",
        ["VersionSource"] = "How package versions are derived (BuildNumber, BuildNumberRegex, or PackageMetadata).",
        ["VersionRegex"] = "Regular expression used when VersionSource is BuildNumberRegex.",
        ["YamlManifestPath"] = "Optional local path to a WinGet YAML/JSON manifest file or directory.",
        ["ManifestArtifactName"] = "Azure Pipelines artifact name containing WinGet YAML/JSON manifests.",
        ["ArtifactYamlPath"] = "Path inside ManifestArtifactName to a WinGet manifest file or directory.",
        ["ManifestRootPath"] = "Root folder path inside ManifestArtifactName (default '/').",
        ["InstallerArtifactName"] = "Optional default artifact name for installer files referenced by discovered manifests.",
        ["TrustManifestHashes"] = "When true, trusts pre-populated InstallerSha256 values in manifests without re-downloading binaries to inspect.",
        ["AllowedPackageIdentifiers"] = "Optional allowlist of PackageIdentifier values permitted from this auto-discovery source.",
        ["ArtifactName"] = "Azure Pipelines build artifact name containing the installer file(s).",
        ["FilePath"] = "Exact path to an installer file inside the artifact or feed archive.",
        ["FilePattern"] = "Glob pattern matching installer file(s) inside the artifact or feed archive.",
        ["FolderPath"] = "Folder path inside the artifact or feed archive to synthesize as a deterministic .zip.",
        ["FolderFilePattern"] = "Glob filter applied to files under FolderPath (default '*').",
        ["StripArchiveRoot"] = "When true, strips a single common top-level directory (such as 'package/' in npm tarballs).",
        ["Feed"] = "Azure Artifacts feed name (optionally with '@view' suffix).",
        ["FeedPackageName"] = "Package name inside the Azure Artifacts feed.",
        ["Protocol"] = "Azure Artifacts feed protocol (Auto, NuGet, Npm, PyPi, or Cargo).",
        ["ServiceIndexUrl"] = "NuGet v3 service index HTTPS URI (for example https://api.nuget.org/v3/index.json).",
        ["NuGetPackageId"] = "NuGet package ID on the NuGet v3 feed.",
        ["UsernameEnvironmentVariable"] = "Optional environment variable name containing a NuGet feed username for HTTP Basic authentication.",
        ["ApiKeyHeaderName"] = "Optional HTTP header name used to send the token environment variable value instead of Authorization.",
        ["TargetFramework"] = "Optional preferred .NET Target Framework Moniker (for example 'net10.0') when a .NET tool package ships multiple TFMs.",
        ["VersionsCount"] = "Optional maximum number of feed versions to expose.",
        ["VersionPattern"] = "Optional glob include filter applied to feed version strings (for example '2.*').",
        ["ExcludeVersionPattern"] = "Optional glob exclusion filter applied to feed version strings.",
        ["VersionFilterRegex"] = "Optional regular expression filter applied to feed version strings (1 second timeout).",
        ["MaxPackages"] = "Maximum number of packages to discover from a feed source.",
        ["IncludePrerelease"] = "When true, includes prerelease versions or releases.",
        ["IncludeUnlisted"] = "When true, includes unlisted feed versions.",
        ["PackageNameQuery"] = "Optional search filter for package names in a feed source.",
        ["PackageNamePattern"] = "Optional glob filter applied to feed package names discovered from FeedSources.",
        ["PackageIdentifierPrefix"] = "Optional prefix prepended to auto-discovered package identifiers.",
        ["ExcludedPackageIdentifiers"] = "Optional blocklist of PackageIdentifier glob patterns excluded from this auto-discovery source.",
        ["Repository"] = "GitHub repository in 'owner/repo' format.",
        ["ApiBaseUrl"] = "Optional GitHub API base HTTPS URI (defaults to https://api.github.com/).",
        ["TokenEnvironmentVariable"] = "Optional environment variable name containing a GitHub token (no secrets in config).",
        ["UseGhCliAuth"] = "When true, falls back to 'gh auth token' when no token environment variable is set.",
        ["TagPattern"] = "Optional glob filter for GitHub Release tag names (e.g., 'v*').",
        ["ExcludeTagPattern"] = "Optional glob exclusion filter for GitHub Release tag names.",
        ["TagRegex"] = "Optional regular expression filter for GitHub Release tag names (1 second timeout).",
        ["ReleaseNamePattern"] = "Optional glob filter for GitHub Release Name values.",
        ["TargetBranch"] = "Optional exact/glob filter on GitHub Release target_commitish branch.",
        ["IncludeDraft"] = "When true, includes draft GitHub Releases.",
        ["ReleasesCount"] = "Optional maximum number of GitHub Releases to expose.",
        ["ManifestAssetPattern"] = "Optional glob matching release-attached WinGet YAML/JSON manifest assets.",
        ["AssetName"] = "Exact GitHub Release asset filename.",
        ["AssetPattern"] = "Glob pattern matching GitHub Release asset filename(s).",
        ["InstallerType"] = "WinGet installer type (msix, appx, msi, wix, burn, exe, inno, nullsoft, portable, zip, font).",
        ["NestedInstallerType"] = "Nested installer type inside a zip archive (portable, exe, msi, inno, nullsoft, wix, burn, msix, appx, font).",
        ["NestedInstallerFiles"] = "Relative paths and optional command aliases for portable/nested installers inside a zip.",
        ["DesiredStateConfiguration"] = "WinGet 1.28.0+ Desired State Configuration (PowerShell and/or DSCv3) resource references for this installer.",
        ["Architecture"] = "Target architecture (x64, arm64, x86, neutral).",
    };

    public static JsonObject GenerateAppSettingsSchema()
    {
        var exporterOptions = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = TransformNode,
        };

        JsonNode redirectorSchema = JsonSchemaExporter.GetJsonSchemaAsNode(
            DscJsonContext.Default.RedirectorOptions,
            exporterOptions);

        if (redirectorSchema is JsonObject redObj)
        {
            redObj["description"] = "WinGet Local Redirector source configuration.";
            redObj["additionalProperties"] = false;
            ApplyScalarDefaults(redObj);
            RewriteInternalRefs(redObj, "#/properties/" + RedirectorOptions.SectionName + "/");
        }

        return new JsonObject
        {
            ["$schema"] = SchemaDialect,
            ["$id"] = CanonicalSchemaUri,
            ["title"] = "WinGet Local Redirector Configuration (appsettings.json)",
            ["description"] = "JSON Schema for %APPDATA%\\winget-local-redirector\\appsettings.json.",
            ["type"] = "object",
            ["additionalProperties"] = true,
            ["properties"] = new JsonObject
            {
                ["$schema"] = new JsonObject
                {
                    ["type"] = "string",
                    ["format"] = "uri",
                    ["description"] = "JSON Schema URI for IDE IntelliSense and validation.",
                },
                ["Logging"] = new JsonObject
                {
                    ["type"] = "object",
                    ["description"] = "Standard ASP.NET Core logging configuration.",
                    ["properties"] = new JsonObject
                    {
                        ["LogLevel"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["additionalProperties"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JsonArray
                                {
                                    (JsonNode?)JsonValue.Create("Trace"),
                                    (JsonNode?)JsonValue.Create("Debug"),
                                    (JsonNode?)JsonValue.Create("Information"),
                                    (JsonNode?)JsonValue.Create("Warning"),
                                    (JsonNode?)JsonValue.Create("Error"),
                                    (JsonNode?)JsonValue.Create("Critical"),
                                    (JsonNode?)JsonValue.Create("None"),
                                },
                            },
                        },
                    },
                },
                ["Kestrel"] = new JsonObject
                {
                    ["type"] = "object",
                    ["description"] = "Optional ASP.NET Core Kestrel server configuration (loopback HTTPS endpoints and optional Certificates:Default).",
                    ["properties"] = new JsonObject
                    {
                        ["Certificates"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["Default"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["description"] = "Default HTTPS certificate for Kestrel loopback listeners (PFX, PEM Path+KeyPath, or Windows Store Subject/Thumbprint).",
                                    ["properties"] = new JsonObject
                                    {
                                        ["Path"] = new JsonObject { ["type"] = "string" },
                                        ["KeyPath"] = new JsonObject { ["type"] = "string" },
                                        ["Password"] = new JsonObject { ["type"] = "string" },
                                        ["Subject"] = new JsonObject { ["type"] = "string" },
                                        ["Thumbprint"] = new JsonObject { ["type"] = "string" },
                                        ["Store"] = new JsonObject { ["type"] = "string" },
                                        ["Location"] = new JsonObject { ["type"] = "string", ["enum"] = CreateStringArray("CurrentUser", "LocalMachine") },
                                        ["AllowInvalid"] = new JsonObject { ["type"] = "boolean" },
                                    },
                                },
                            },
                        },
                        ["Endpoints"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["description"] = "Optional Kestrel endpoints (loopback HTTPS URLs only).",
                        },
                    },
                },
                [RedirectorOptions.SectionName] = redirectorSchema,
            },
        };
    }

    public static string GenerateIndentedJson()
    {
        JsonObject schema = GenerateAppSettingsSchema();
        return JsonSerializer.Serialize(schema, DscIndentedJsonContext.Default.JsonObject) + "\n";
    }

    private static JsonNode TransformNode(JsonSchemaExporterContext context, JsonNode schema)
    {
        if (schema is not JsonObject obj)
        {
            return schema;
        }

        if (IsObjectSchema(obj))
        {
            obj["additionalProperties"] = false;
            ApplyTypeRequiredProperties(context.TypeInfo.Type, obj);
            ApplyTypeDefaults(context.TypeInfo.Type, obj);
        }

        string? propName = context.PropertyInfo?.Name;
        if (propName is not null)
        {
            if (PropertyDescriptions.TryGetValue(propName, out string? desc))
            {
                obj["description"] = desc;
            }

            ApplyPropertyConstraints(propName, obj);
        }

        return obj;
    }

    private static bool IsObjectSchema(JsonObject obj)
    {
        if (obj["type"] is JsonValue tv && tv.TryGetValue(out string? ts) && ts == "object")
        {
            return true;
        }

        return obj["type"] is JsonArray arr
            && arr.Any(n => n is JsonValue v && v.TryGetValue(out string? s) && s == "object");
    }

    private static void ApplyPropertyConstraints(string propName, JsonObject obj)
    {
        switch (propName)
        {
            case "SourceIdentifier":
                obj["minLength"] = 3;
                break;
            case "Port":
                obj["minimum"] = 1;
                obj["maximum"] = 65535;
                break;
            case "DefaultOrganization":
            case "Organization":
            case "ApiBaseUrl":
            case "ServiceIndexUrl":
                obj["pattern"] = "^https://";
                break;
            case "Repository":
                obj["pattern"] = "^[^/\\s]+/[^/\\s]+$";
                break;
            case "BuildsPerPackage":
            case "MaxInspectedCacheEntries":
            case "DefinitionId":
            case "BuildsCount":
            case "VersionsCount":
            case "ReleasesCount":
            case "MaxPackages":
                obj["minimum"] = 1;
                break;
            case "Location":
                obj["enum"] = CreateStringArray("CurrentUser", "LocalMachine", null);
                break;
            case "BuildTags":
            case "RequiredStages":
                if (obj["items"] is JsonObject buildTagsItems)
                {
                    buildTagsItems["minLength"] = 1;
                    buildTagsItems["pattern"] = ".*\\S.*";
                }
                break;
            case "MetadataCacheTtlSeconds":
                obj["minimum"] = 0;
                break;
            case "InstallerType":
                obj["enum"] = CreateStringArray("msix", "appx", "msi", "wix", "burn", "exe", "inno", "nullsoft", "portable", "zip", "font", null);
                break;
            case "NestedInstallerType":
                obj["enum"] = CreateStringArray("msix", "appx", "msi", "wix", "burn", "exe", "inno", "nullsoft", "portable", "font", null);
                break;
            case "Architecture":
                obj["enum"] = CreateStringArray("x64", "arm64", "x86", "neutral", null);
                break;
        }
    }

    private static void ApplyTypeRequiredProperties(Type type, JsonObject obj)
    {
        string[]? required = type switch
        {
            _ when type == typeof(PackageMappingConfig) => ["PackageIdentifier", "Project", "DefinitionId"],
            _ when type == typeof(PipelineSourceConfig) => ["Project", "DefinitionId", "ManifestArtifactName"],
            _ when type == typeof(FeedPackageConfig) => ["PackageIdentifier", "Feed", "FeedPackageName"],
            _ when type == typeof(FeedSourceConfig) => ["Feed"],
            _ when type == typeof(NuGetPackageConfig) => ["PackageIdentifier", "NuGetPackageId"],
            _ when type == typeof(NuGetSourceConfig) => ["ServiceIndexUrl"],
            _ when type == typeof(GitHubPackageConfig) => ["PackageIdentifier", "Repository"],
            _ when type == typeof(GitHubSourceConfig) => ["Repository"],
            _ when type == typeof(InstallerMappingConfig) => ["ArtifactName"],
            _ when type == typeof(NestedInstallerFileConfig) => ["RelativeFilePath"],
            _ when type == typeof(ExpectedReturnCodeDto) => ["InstallerReturnCode", "ReturnResponse"],
            _ when type == typeof(PackageDependencyDto) => ["PackageIdentifier"],
            _ => null,
        };

        if (required is not null)
        {
            obj["required"] = CreateStringArray(required);
        }
    }

    private static void ApplyTypeDefaults(Type type, JsonObject obj)
    {
        if (obj["properties"] is not JsonObject props)
        {
            return;
        }

        if (type == typeof(PackageMappingConfig))
        {
            SetDefault(props, "VersionSource", "BuildNumber");
            SetDefault(props, "TrustManifestHashes", true);
            SetDefault(props, "AllowStageWarnings", false);
        }
        else if (type == typeof(PipelineSourceConfig))
        {
            SetDefault(props, "ManifestRootPath", "/");
            SetDefault(props, "VersionSource", "PackageMetadata");
            SetDefault(props, "TrustManifestHashes", true);
            SetDefault(props, "AllowStageWarnings", false);
        }
        else if (type == typeof(FeedPackageConfig))
        {
            SetDefault(props, "Protocol", "Auto");
            SetDefault(props, "IncludePrerelease", false);
            SetDefault(props, "IncludeUnlisted", false);
            SetDefault(props, "VersionSource", "PackageMetadata");
            SetDefault(props, "TrustManifestHashes", true);
        }
        else if (type == typeof(FeedSourceConfig))
        {
            SetDefault(props, "Protocol", "Auto");
            SetDefault(props, "MaxPackages", 25);
            SetDefault(props, "IncludePrerelease", false);
            SetDefault(props, "IncludeUnlisted", false);
            SetDefault(props, "TrustManifestHashes", true);
        }
        else if (type == typeof(NuGetPackageConfig))
        {
            SetDefault(props, "ServiceIndexUrl", "https://api.nuget.org/v3/index.json");
            SetDefault(props, "UseGhCliAuth", true);
            SetDefault(props, "IncludePrerelease", false);
            SetDefault(props, "IncludeUnlisted", false);
            SetDefault(props, "VersionSource", "PackageMetadata");
            SetDefault(props, "TrustManifestHashes", true);
        }
        else if (type == typeof(NuGetSourceConfig))
        {
            SetDefault(props, "ServiceIndexUrl", "https://api.nuget.org/v3/index.json");
            SetDefault(props, "UseGhCliAuth", true);
            SetDefault(props, "MaxPackages", 25);
            SetDefault(props, "IncludePrerelease", false);
            SetDefault(props, "IncludeUnlisted", false);
            SetDefault(props, "TrustManifestHashes", true);
        }
        else if (type == typeof(GitHubPackageConfig))
        {
            SetDefault(props, "UseGhCliAuth", true);
            SetDefault(props, "IncludePrerelease", false);
            SetDefault(props, "IncludeDraft", false);
            SetDefault(props, "VersionSource", "PackageMetadata");
            SetDefault(props, "TrustManifestHashes", true);
        }
        else if (type == typeof(GitHubSourceConfig))
        {
            SetDefault(props, "UseGhCliAuth", true);
            SetDefault(props, "IncludePrerelease", false);
            SetDefault(props, "IncludeDraft", false);
            SetDefault(props, "TrustManifestHashes", true);
        }
        else if (type == typeof(InstallerMappingConfig))
        {
            SetDefault(props, "FolderFilePattern", "*");
        }
        else if (type == typeof(HttpsCertificateConfig))
        {
            SetDefault(props, "Store", "My");
            SetDefault(props, "Location", "CurrentUser");
            SetDefault(props, "AllowInvalid", false);
        }
        else if (type == typeof(FeedInstallerMappingConfig))
        {
            SetDefault(props, "FolderFilePattern", "*");
            SetDefault(props, "StripArchiveRoot", false);
        }
    }

    private static void ApplyScalarDefaults(JsonObject redirectorObj)
    {
        if (redirectorObj["properties"] is not JsonObject props)
        {
            return;
        }

        SetDefault(props, "SourceIdentifier", "Local.AdoRedirector");
        SetDefault(props, "Port", RedirectorOptions.DefaultPort);
        SetDefault(props, "DefaultOrganization", "https://dev.azure.com/myorg/");
        SetDefault(props, "DefaultTenantId", "organizations");
        SetDefault(props, "BuildsPerPackage", 5);
        SetDefault(props, "MetadataCacheTtlSeconds", 300);
        SetDefault(props, "MaxInspectedCacheEntries", 500);
        SetDefault(props, "RequireBranchFilter", false);
    }

    private static void SetDefault(JsonObject props, string propertyName, JsonNode? defaultValue)
    {
        if (props[propertyName] is JsonObject propObj)
        {
            propObj["default"] = defaultValue;
        }
    }

    private static JsonArray CreateStringArray(params string?[] values)
    {
        var arr = new JsonArray();
        foreach (string? v in values)
        {
            arr.Add(v is null ? null : (JsonNode?)JsonValue.Create(v));
        }

        return arr;
    }

    private static void RewriteInternalRefs(JsonNode? node, string newPrefix)
    {
        if (node is JsonObject obj)
        {
            if (obj["$ref"] is JsonValue refVal
                && refVal.TryGetValue(out string? refStr)
                && refStr.StartsWith("#/", StringComparison.Ordinal))
            {
                obj["$ref"] = newPrefix + refStr[2..];
            }

            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                RewriteInternalRefs(kvp.Value, newPrefix);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                RewriteInternalRefs(item, newPrefix);
            }
        }
    }
}
