using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WingetRedirector.Core.Configuration;
using Xunit;

namespace WingetRedirector.Tests;

public sealed class AppSettingsSchemaTests
{
    [Fact]
    public void CommittedSchema_MatchesGeneratorAndAllInternalRefsResolve()
    {
        string repoRoot = FindRepoRoot();
        string schemaPath = Path.Combine(repoRoot, "schemas", "appsettings.schema.json");
        Assert.True(File.Exists(schemaPath), $"Expected schema file at '{schemaPath}'.");

        string committedText = File.ReadAllText(schemaPath).Replace("\r\n", "\n", StringComparison.Ordinal);
        string generatedText = AppSettingsSchemaGenerator.GenerateIndentedJson().Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(generatedText, committedText);

        JsonObject root = JsonNode.Parse(committedText)!.AsObject();
        Assert.Equal(AppSettingsSchemaGenerator.SchemaDialect, root["$schema"]!.GetValue<string>());
        Assert.Equal(AppSettingsSchemaGenerator.CanonicalSchemaUri, root["$id"]!.GetValue<string>());

        List<string> refs = [];
        CollectRefs(root, refs);
        Assert.NotEmpty(refs);
        foreach (string r in refs)
        {
            JsonNode? resolved = ResolveJsonPointer(root, r);
            Assert.NotNull(resolved);
        }
    }

    [Fact]
    public void CommittedSchema_CoversAllRedirectorOptionsAndNestedConfigProperties()
    {
        JsonObject root = AppSettingsSchemaGenerator.GenerateAppSettingsSchema();
        JsonObject redirector = root["properties"]!["Redirector"]!.AsObject();

        AssertAllPublicPropertiesPresent(typeof(RedirectorOptions), redirector);
        AssertAllPublicPropertiesPresent(typeof(PackageMappingConfig), redirector["properties"]!["Packages"]!["items"]!.AsObject());
        AssertAllPublicPropertiesPresent(typeof(PipelineSourceConfig), redirector["properties"]!["PipelineSources"]!["items"]!.AsObject());
        AssertAllPublicPropertiesPresent(typeof(FeedPackageConfig), redirector["properties"]!["FeedPackages"]!["items"]!.AsObject());
        AssertAllPublicPropertiesPresent(typeof(FeedSourceConfig), redirector["properties"]!["FeedSources"]!["items"]!.AsObject());
        AssertAllPublicPropertiesPresent(typeof(NuGetPackageConfig), redirector["properties"]!["NuGetPackages"]!["items"]!.AsObject());
        AssertAllPublicPropertiesPresent(typeof(NuGetSourceConfig), redirector["properties"]!["NuGetSources"]!["items"]!.AsObject());
        AssertAllPublicPropertiesPresent(typeof(GitHubPackageConfig), redirector["properties"]!["GitHubPackages"]!["items"]!.AsObject());
        AssertAllPublicPropertiesPresent(typeof(GitHubSourceConfig), redirector["properties"]!["GitHubSources"]!["items"]!.AsObject());
        AssertAllPublicPropertiesPresent(
            typeof(InstallerMappingConfig),
            redirector["properties"]!["Packages"]!["items"]!["properties"]!["Installers"]!["items"]!.AsObject());
        AssertAllPublicPropertiesPresent(
            typeof(FeedInstallerMappingConfig),
            redirector["properties"]!["FeedPackages"]!["items"]!["properties"]!["Installers"]!["items"]!.AsObject());
        AssertAllPublicPropertiesPresent(
            typeof(GitHubInstallerMappingConfig),
            redirector["properties"]!["GitHubPackages"]!["items"]!["properties"]!["Installers"]!["items"]!.AsObject());

        JsonObject packageSchema = redirector["properties"]!["Packages"]!["items"]!.AsObject();
        Assert.True(SchemaAllowsType(packageSchema["properties"]!["BuildTags"]!.AsObject(), "array"));
        Assert.True(SchemaAllowsType(packageSchema["properties"]!["BuildReasons"]!.AsObject(), "array"));
        Assert.True(SchemaAllowsType(packageSchema["properties"]!["BuildResults"]!.AsObject(), "array"));
        Assert.True(SchemaAllowsType(packageSchema["properties"]!["BuildNumberPattern"]!.AsObject(), "string"));
        Assert.True(SchemaAllowsType(packageSchema["properties"]!["BuildNumberRegex"]!.AsObject(), "string"));
        Assert.True(SchemaAllowsType(packageSchema["properties"]!["RequiredStages"]!.AsObject(), "array"));
        Assert.True(SchemaAllowsType(packageSchema["properties"]!["AllowStageWarnings"]!.AsObject(), "boolean"));
    }

    [Fact]
    public void DefaultServerAppSettings_ReferencesCanonicalSchemaAndValidates()
    {
        string repoRoot = FindRepoRoot();
        string defaultAppSettingsPath = Path.Combine(repoRoot, "src", "WingetRedirector.Server", "appsettings.json");
        JsonObject appSettings = JsonNode.Parse(File.ReadAllText(defaultAppSettingsPath))!.AsObject();
        Assert.Equal(AppSettingsSchemaGenerator.CanonicalSchemaUri, appSettings["$schema"]!.GetValue<string>());

        JsonObject schema = AppSettingsSchemaGenerator.GenerateAppSettingsSchema();
        List<string> errors = ValidateAgainstSchema(schema, schema, appSettings, "$");
        Assert.Empty(errors);
    }

    [Fact]
    public void SampleFullConfig_ValidatesAgainstSchema_AndInvalidSamplesFail()
    {
        JsonObject schema = AppSettingsSchemaGenerator.GenerateAppSettingsSchema();

        JsonObject validConfig = JsonNode.Parse("""
            {
              "$schema": "https://raw.githubusercontent.com/shmuelie/winget-local-redirector/main/schemas/appsettings.schema.json",
              "Redirector": {
                "SourceIdentifier": "Local.AdoRedirector",
                "Port": 50443,
                "DefaultOrganization": "https://dev.azure.com/contoso/",
                "DefaultTenantId": "organizations",
                "BuildsPerPackage": 5,
                "Packages": [
                  {
                    "PackageIdentifier": "Contoso.App",
                    "Project": "Main",
                    "DefinitionId": 100,
                    "VersionSource": "BuildNumber",
                    "Installers": [
                      {
                        "ArtifactName": "drop",
                        "FilePattern": "*.msix",
                        "InstallerType": "msix",
                        "Architecture": "x64",
                        "DesiredStateConfiguration": {
                          "DSCv3": {
                            "Resources": [{ "Type": "Contoso.App/Config" }]
                          }
                        }
                      },
                      { "ArtifactName": "fonts", "FilePattern": "*.ttf", "InstallerType": "font", "Architecture": "neutral" }
                    ]
                  }
                ],
                "PipelineSources": [
                  { "Project": "Main", "DefinitionId": 200, "ManifestArtifactName": "manifests" }
                ],
                "FeedPackages": [
                  { "PackageIdentifier": "Contoso.Tool", "Feed": "Tools-feed", "FeedPackageName": "Contoso.Tool", "Protocol": "NuGet" }
                ],
                "FeedSources": [
                  { "Feed": "Tools-feed", "Protocol": "Npm", "MaxPackages": 10 }
                ],
                "GitHubPackages": [
                  {
                    "PackageIdentifier": "Octo.App",
                    "Repository": "octo/app",
                    "Installers": [{ "AssetPattern": "*.msi", "InstallerType": "msi" }]
                  }
                ],
                "GitHubSources": [
                  { "Repository": "octo/tools", "TagPattern": "v*" }
                ]
              }
            }
            """)!.AsObject();

        Assert.Empty(ValidateAgainstSchema(schema, schema, validConfig, "$"));

        JsonObject invalidConfig = JsonNode.Parse("""
            {
              "Redirector": {
                "SourceIdentifier": "ab",
                "Port": 70000,
                "DefaultOrganization": "http://insecure.example/",
                "UnknownExtraField": true,
                "GitHubSources": [
                  { "Repository": "not-valid-repo" }
                ]
              }
            }
            """)!.AsObject();

        List<string> invalidErrors = ValidateAgainstSchema(schema, schema, invalidConfig, "$");
        Assert.Contains(invalidErrors, e => e.Contains("SourceIdentifier"));
        Assert.Contains(invalidErrors, e => e.Contains("Port"));
        Assert.Contains(invalidErrors, e => e.Contains("DefaultOrganization"));
        Assert.Contains(invalidErrors, e => e.Contains("UnknownExtraField"));
        Assert.Contains(invalidErrors, e => e.Contains("Repository"));
    }

    private static void AssertAllPublicPropertiesPresent(Type type, JsonObject objectSchema)
    {
        JsonObject props = objectSchema["properties"]!.AsObject();
        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Assert.True(props.ContainsKey(prop.Name), $"Schema for '{type.Name}' is missing property '{prop.Name}'.");
        }
    }

    private static void CollectRefs(JsonNode? node, List<string> refs)
    {
        if (node is JsonObject obj)
        {
            if (obj["$ref"] is JsonValue v && v.TryGetValue(out string? s))
            {
                refs.Add(s);
            }

            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                CollectRefs(kvp.Value, refs);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                CollectRefs(item, refs);
            }
        }
    }

    private static JsonNode? ResolveJsonPointer(JsonObject root, string pointer)
    {
        if (!pointer.StartsWith("#/", StringComparison.Ordinal))
        {
            return null;
        }

        JsonNode? current = root;
        foreach (string rawSegment in pointer[2..].Split('/'))
        {
            string segment = rawSegment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (current is JsonObject obj && obj.TryGetPropertyValue(segment, out JsonNode? next))
            {
                current = next;
            }
            else
            {
                return null;
            }
        }

        return current;
    }

    private static List<string> ValidateAgainstSchema(JsonObject rootSchema, JsonObject schema, JsonNode? instance, string path)
    {
        List<string> errors = [];
        if (schema["$ref"] is JsonValue refVal && refVal.TryGetValue(out string? refStr))
        {
            JsonObject? target = ResolveJsonPointer(rootSchema, refStr) as JsonObject;
            if (target is null)
            {
                errors.Add($"{path}: unresolved $ref '{refStr}'");
                return errors;
            }

            return ValidateAgainstSchema(rootSchema, target, instance, path);
        }

        if (instance is null)
        {
            if (!SchemaAllowsType(schema, "null"))
            {
                errors.Add($"{path}: null is not allowed");
            }

            return errors;
        }

        if (schema["enum"] is JsonArray enumArr)
        {
            bool matched = enumArr.Any(e => e?.ToJsonString() == instance.ToJsonString());
            if (!matched)
            {
                errors.Add($"{path}: value {instance.ToJsonString()} is not in enum");
            }
        }

        if (instance is JsonObject obj)
        {
            if (!SchemaAllowsType(schema, "object"))
            {
                errors.Add($"{path}: expected non-object");
                return errors;
            }

            if (schema["required"] is JsonArray reqArr)
            {
                foreach (JsonNode? reqNode in reqArr)
                {
                    string req = reqNode!.GetValue<string>();
                    if (!obj.ContainsKey(req))
                    {
                        errors.Add($"{path}: missing required property '{req}'");
                    }
                }
            }

            JsonObject? propSchemas = schema["properties"] as JsonObject;
            bool allowAdditional = schema["additionalProperties"] is not JsonValue ap || !ap.TryGetValue(out bool apBool) || apBool;
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                if (propSchemas is not null && propSchemas[kvp.Key] is JsonObject propSchema)
                {
                    errors.AddRange(ValidateAgainstSchema(rootSchema, propSchema, kvp.Value, $"{path}.{kvp.Key}"));
                }
                else if (!allowAdditional)
                {
                    errors.Add($"{path}.{kvp.Key}: additional property not allowed");
                }
            }
        }
        else if (instance is JsonArray arr)
        {
            if (!SchemaAllowsType(schema, "array"))
            {
                errors.Add($"{path}: expected non-array");
                return errors;
            }

            if (schema["items"] is JsonObject itemSchema)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    errors.AddRange(ValidateAgainstSchema(rootSchema, itemSchema, arr[i], $"{path}[{i}]"));
                }
            }
        }
        else if (instance is JsonValue val)
        {
            if (val.TryGetValue(out string? str))
            {
                if (!SchemaAllowsType(schema, "string"))
                {
                    errors.Add($"{path}: unexpected string");
                }

                if (schema["minLength"] is JsonValue minLenVal && minLenVal.TryGetValue(out int minLen) && str.Length < minLen)
                {
                    errors.Add($"{path}: length {str.Length} < minLength {minLen}");
                }

                if (schema["pattern"] is JsonValue patVal && patVal.TryGetValue(out string? pat) && !Regex.IsMatch(str, pat))
                {
                    errors.Add($"{path}: '{str}' does not match pattern '{pat}'");
                }
            }
            else if (TryGetInt64(val, out long num))
            {
                if (!SchemaAllowsType(schema, "integer") && !SchemaAllowsType(schema, "number"))
                {
                    errors.Add($"{path}: unexpected integer");
                }

                if (schema["minimum"] is JsonValue minVal && TryGetInt64(minVal, out long min) && num < min)
                {
                    errors.Add($"{path}: {num} < minimum {min}");
                }

                if (schema["maximum"] is JsonValue maxVal && TryGetInt64(maxVal, out long max) && num > max)
                {
                    errors.Add($"{path}: {num} > maximum {max}");
                }
            }
        }

        return errors;
    }

    private static bool TryGetInt64(JsonValue val, out long result)
    {
        if (val.TryGetValue(out long l))
        {
            result = l;
            return true;
        }

        if (val.TryGetValue(out int i))
        {
            result = i;
            return true;
        }

        result = 0;
        return false;
    }

    private static bool SchemaAllowsType(JsonObject schema, string expectedType)
    {
        if (schema["type"] is null)
        {
            return true;
        }

        if (schema["type"] is JsonValue v && v.TryGetValue(out string? s))
        {
            return string.Equals(s, expectedType, StringComparison.Ordinal);
        }

        if (schema["type"] is JsonArray arr)
        {
            return arr.Any(n => n is JsonValue av && av.TryGetValue(out string? asStr) && asStr == expectedType);
        }

        return false;
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "WingetLocalRedirector.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate WingetLocalRedirector.slnx above test output directory.");
    }
}
