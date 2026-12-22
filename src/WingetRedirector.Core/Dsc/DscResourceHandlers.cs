using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core.Dsc;

public interface IDscResourceHandler
{
    string CliName { get; }
    string ResourceType { get; }
    bool SupportsDelete { get; }

    JsonObject Get(string configPath, JsonObject rawInput, bool echoConfigPath);
    (JsonObject State, List<string> Diff) Test(string configPath, JsonObject rawInput, bool echoConfigPath);
    (JsonObject State, List<string> Diff) Set(string configPath, JsonObject rawInput, bool echoConfigPath);
    void Delete(string configPath, JsonObject rawInput);
    IReadOnlyList<JsonObject> Export(string configPath, JsonObject rawInput, bool echoConfigPath);
    JsonObject GetSchema();
}

internal sealed class SettingsDscHandler : IDscResourceHandler
{
    private static readonly HashSet<string> IgnoredKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ConfigPath",
        "_inDesiredState",
    };

    public string CliName => "settings";
    public string ResourceType => "Shmuelie.WinGetLocalRedirector/Settings";
    public bool SupportsDelete => false;

    public JsonObject Get(string configPath, JsonObject rawInput, bool echoConfigPath)
    {
        _ = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscSettingsResource);
        ConfigDocument doc = ConfigFileStore.Load(configPath);
        return BuildState(doc.Options, echoConfigPath ? configPath : null);
    }

    public (JsonObject State, List<string> Diff) Test(string configPath, JsonObject rawInput, bool echoConfigPath)
    {
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscSettingsResource);
        DscSettingsResource desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscJsonContext.Default.DscSettingsResource);
        JsonObject desiredNorm = DscJsonHelpers.SerializeToObject(desired, DscJsonContext.Default.DscSettingsResource);

        ConfigDocument doc = ConfigFileStore.Load(configPath);
        JsonObject actual = BuildState(doc.Options, echoConfigPath ? configPath : null);

        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);
        List<string> diff = DscJsonHelpers.ComputeDiff(desiredNorm, actual, specifiedKeys, IgnoredKeys);
        actual["_inDesiredState"] = diff.Count == 0;
        return (actual, diff);
    }

    public (JsonObject State, List<string> Diff) Set(string configPath, JsonObject rawInput, bool echoConfigPath)
    {
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscSettingsResource);
        DscSettingsResource desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscJsonContext.Default.DscSettingsResource);
        JsonObject desiredNorm = DscJsonHelpers.SerializeToObject(desired, DscJsonContext.Default.DscSettingsResource);
        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);

        return ConfigFileStore.Mutate(configPath, doc =>
        {
            JsonObject actualBefore = BuildState(doc.Options, echoConfigPath ? configPath : null);
            List<string> diff = DscJsonHelpers.ComputeDiff(desiredNorm, actualBefore, specifiedKeys, IgnoredKeys);
            if (diff.Count == 0)
            {
                return (false, (actualBefore, diff));
            }

            foreach (string key in diff)
            {
                desiredNorm.TryGetPropertyValue(key, out JsonNode? newVal);
                DscJsonHelpers.SetOrRemoveCaseInsensitive(doc.RedirectorNode, key, newVal);
            }

            RedirectorOptions updated = ConfigFileStore.DeserializeOptions(doc.RedirectorNode, configPath);
            JsonObject actualAfter = BuildState(updated, echoConfigPath ? configPath : null);
            return (true, (actualAfter, diff));
        });
    }

    public void Delete(string configPath, JsonObject rawInput)
        => throw new DscException(DscExitCodes.InvalidInput, $"Resource '{ResourceType}' does not support delete.");

    public IReadOnlyList<JsonObject> Export(string configPath, JsonObject rawInput, bool echoConfigPath)
        => [Get(configPath, rawInput, echoConfigPath)];

    public JsonObject GetSchema()
        => DscSchemaGenerator.GenerateSchema(
            DscJsonContext.Default.DscSettingsResource,
            "WinGet Local Redirector Settings",
            "Manages top-level Redirector scalar settings in appsettings.json without modifying package or source lists.");

    private static JsonObject BuildState(RedirectorOptions options, string? configPath)
    {
        var state = new DscSettingsResource
        {
            ConfigPath = configPath,
            SourceIdentifier = options.SourceIdentifier,
            Port = options.Port,
            DefaultOrganization = options.DefaultOrganization,
            DefaultTenantId = options.DefaultTenantId,
            BuildsPerPackage = options.BuildsPerPackage,
            MetadataCacheTtlSeconds = options.MetadataCacheTtlSeconds,
            MaxInspectedCacheEntries = options.MaxInspectedCacheEntries,
            CallerHeaderSecret = options.CallerHeaderSecret,
            RequireBranchFilter = options.RequireBranchFilter,
            MetadataCachePath = options.MetadataCachePath,
        };
        return DscJsonHelpers.SerializeToObject(state, DscJsonContext.Default.DscSettingsResource);
    }
}

internal sealed class ConfigDscHandler : IDscResourceHandler
{
    private static readonly HashSet<string> IgnoredKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ConfigPath",
        "_inDesiredState",
    };

    public string CliName => "config";
    public string ResourceType => "Shmuelie.WinGetLocalRedirector/Config";
    public bool SupportsDelete => false;

    public JsonObject Get(string configPath, JsonObject rawInput, bool echoConfigPath)
    {
        _ = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscConfigResource);
        ConfigDocument doc = ConfigFileStore.Load(configPath);
        return BuildState(doc.Options, echoConfigPath ? configPath : null);
    }

    public (JsonObject State, List<string> Diff) Test(string configPath, JsonObject rawInput, bool echoConfigPath)
    {
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscConfigResource);
        DscConfigResource desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscJsonContext.Default.DscConfigResource);
        JsonObject desiredNorm = DscJsonHelpers.SerializeToObject(desired, DscJsonContext.Default.DscConfigResource);

        ConfigDocument doc = ConfigFileStore.Load(configPath);
        JsonObject actual = BuildState(doc.Options, echoConfigPath ? configPath : null);

        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);
        List<string> diff = DscJsonHelpers.ComputeDiff(desiredNorm, actual, specifiedKeys, IgnoredKeys);
        actual["_inDesiredState"] = diff.Count == 0;
        return (actual, diff);
    }

    public (JsonObject State, List<string> Diff) Set(string configPath, JsonObject rawInput, bool echoConfigPath)
    {
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscConfigResource);
        DscConfigResource desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscJsonContext.Default.DscConfigResource);
        JsonObject desiredNorm = DscJsonHelpers.SerializeToObject(desired, DscJsonContext.Default.DscConfigResource);
        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);

        return ConfigFileStore.Mutate(configPath, doc =>
        {
            JsonObject actualBefore = BuildState(doc.Options, echoConfigPath ? configPath : null);
            List<string> diff = DscJsonHelpers.ComputeDiff(desiredNorm, actualBefore, specifiedKeys, IgnoredKeys);
            if (diff.Count == 0)
            {
                return (false, (actualBefore, diff));
            }

            foreach (string key in diff)
            {
                desiredNorm.TryGetPropertyValue(key, out JsonNode? newVal);
                DscJsonHelpers.SetOrRemoveCaseInsensitive(doc.RedirectorNode, key, newVal);
            }

            RedirectorOptions updated = ConfigFileStore.DeserializeOptions(doc.RedirectorNode, configPath);
            JsonObject actualAfter = BuildState(updated, echoConfigPath ? configPath : null);
            return (true, (actualAfter, diff));
        });
    }

    public void Delete(string configPath, JsonObject rawInput)
        => throw new DscException(DscExitCodes.InvalidInput, $"Resource '{ResourceType}' does not support delete.");

    public IReadOnlyList<JsonObject> Export(string configPath, JsonObject rawInput, bool echoConfigPath)
        => [Get(configPath, rawInput, echoConfigPath)];

    public JsonObject GetSchema()
        => DscSchemaGenerator.GenerateSchema(
            DscJsonContext.Default.DscConfigResource,
            "WinGet Local Redirector Configuration",
            "Manages the complete Redirector configuration section in appsettings.json.");

    private static JsonObject BuildState(RedirectorOptions options, string? configPath)
    {
        var state = new DscConfigResource
        {
            ConfigPath = configPath,
            SourceIdentifier = options.SourceIdentifier,
            Port = options.Port,
            DefaultOrganization = options.DefaultOrganization,
            DefaultTenantId = options.DefaultTenantId,
            BuildsPerPackage = options.BuildsPerPackage,
            MetadataCacheTtlSeconds = options.MetadataCacheTtlSeconds,
            MaxInspectedCacheEntries = options.MaxInspectedCacheEntries,
            CallerHeaderSecret = options.CallerHeaderSecret,
            RequireBranchFilter = options.RequireBranchFilter,
            MetadataCachePath = options.MetadataCachePath,
            Packages = options.Packages,
            PipelineSources = options.PipelineSources,
            FeedPackages = options.FeedPackages,
            FeedSources = options.FeedSources,
            GitHubPackages = options.GitHubPackages,
            GitHubSources = options.GitHubSources,
        };
        return DscJsonHelpers.SerializeToObject(state, DscJsonContext.Default.DscConfigResource);
    }
}

internal abstract class ListItemDscHandler<TDsc, TItem> : IDscResourceHandler
    where TDsc : class
    where TItem : class
{
    private static readonly HashSet<string> MetaKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ConfigPath",
        "_exist",
        "_inDesiredState",
    };

    public abstract string CliName { get; }
    public abstract string ResourceType { get; }
    public bool SupportsDelete => true;

    protected abstract string ArrayPropertyName { get; }
    protected abstract JsonTypeInfo<TDsc> DscTypeInfo { get; }
    protected abstract JsonTypeInfo<TItem> ItemTypeInfo { get; }
    protected abstract IReadOnlyList<string> RequiredKeyProperties { get; }
    protected abstract IReadOnlySet<string> IdentityKeyProperties { get; }
    protected abstract string SchemaTitle { get; }
    protected abstract string SchemaDescription { get; }

    protected abstract List<TItem> GetList(RedirectorOptions options);
    protected abstract void ValidateKey(TDsc input);
    protected abstract bool MatchesKey(TItem item, TDsc input);
    protected abstract bool? GetDesiredExist(TDsc input);
    protected abstract JsonObject BuildAbsentState(TDsc input, string? configPath);

    public JsonObject Get(string configPath, JsonObject rawInput, bool echoConfigPath)
    {
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscTypeInfo);
        TDsc query = DscJsonHelpers.DeserializeOrThrow(canonical, DscTypeInfo);
        ValidateKey(query);

        ConfigDocument doc = ConfigFileStore.Load(configPath);
        TItem? existing = FindItem(GetList(doc.Options), query);
        return existing is null
            ? BuildAbsentState(query, echoConfigPath ? configPath : null)
            : BuildPresentState(existing, echoConfigPath ? configPath : null);
    }

    public (JsonObject State, List<string> Diff) Test(string configPath, JsonObject rawInput, bool echoConfigPath)
    {
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscTypeInfo);
        TDsc desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscTypeInfo);
        ValidateKey(desired);

        bool wantExist = GetDesiredExist(desired) ?? true;
        ConfigDocument doc = ConfigFileStore.Load(configPath);
        TItem? existing = FindItem(GetList(doc.Options), desired);
        string? echoedPath = echoConfigPath ? configPath : null;

        if (!wantExist)
        {
            if (existing is null)
            {
                JsonObject absent = BuildAbsentState(desired, echoedPath);
                absent["_inDesiredState"] = true;
                return (absent, []);
            }

            JsonObject present = BuildPresentState(existing, echoedPath);
            present["_inDesiredState"] = false;
            return (present, ["_exist"]);
        }

        if (existing is null)
        {
            JsonObject absent = BuildAbsentState(desired, echoedPath);
            absent["_inDesiredState"] = false;
            List<string> missingDiff = ["_exist"];
            foreach (KeyValuePair<string, JsonNode?> kvp in canonical)
            {
                if (!MetaKeys.Contains(kvp.Key))
                {
                    missingDiff.Add(kvp.Key);
                }
            }

            return (absent, missingDiff);
        }

        JsonObject actual = BuildPresentState(existing, echoedPath);
        JsonObject desiredNorm = NormalizeDesiredForCompare(canonical, desired);
        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);
        List<string> diff = DscJsonHelpers.ComputeDiff(desiredNorm, actual, specifiedKeys, BuildIgnoredKeysForMatchedItem());
        actual["_inDesiredState"] = diff.Count == 0;
        return (actual, diff);
    }

    public (JsonObject State, List<string> Diff) Set(string configPath, JsonObject rawInput, bool echoConfigPath)
    {
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscTypeInfo);
        TDsc desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscTypeInfo);
        ValidateKey(desired);

        bool wantExist = GetDesiredExist(desired) ?? true;
        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);
        string? echoedPath = echoConfigPath ? configPath : null;

        return ConfigFileStore.Mutate(configPath, doc =>
        {
            List<TItem> list = GetList(doc.Options);
            int idx = FindIndex(list, desired);

            if (!wantExist)
            {
                if (idx < 0)
                {
                    return (false, (BuildAbsentState(desired, echoedPath), new List<string>()));
                }

                list.RemoveAt(idx);
                WriteListToNode(doc.RedirectorNode, list);
                return (true, (BuildAbsentState(desired, echoedPath), new List<string> { "_exist" }));
            }

            if (idx < 0)
            {
                JsonObject newItemObj = StripMetaKeys(canonical);
                TItem newItem = DscJsonHelpers.DeserializeOrThrow(newItemObj, ItemTypeInfo);
                list.Add(newItem);
                WriteListToNode(doc.RedirectorNode, list);

                List<string> addedDiff = ["_exist"];
                foreach (string key in specifiedKeys)
                {
                    if (!MetaKeys.Contains(key))
                    {
                        addedDiff.Add(key);
                    }
                }

                return (true, (BuildPresentState(newItem, echoedPath), addedDiff));
            }

            TItem existing = list[idx];
            JsonObject actualBefore = BuildPresentState(existing, echoedPath);
            JsonObject desiredNorm = NormalizeDesiredForCompare(canonical, desired);
            List<string> diff = DscJsonHelpers.ComputeDiff(desiredNorm, actualBefore, specifiedKeys, BuildIgnoredKeysForMatchedItem());
            if (diff.Count == 0)
            {
                return (false, (actualBefore, diff));
            }

            JsonObject mergedObj = DscJsonHelpers.SerializeToObject(existing, ItemTypeInfo);
            foreach (string key in diff)
            {
                desiredNorm.TryGetPropertyValue(key, out JsonNode? newVal);
                DscJsonHelpers.SetOrRemoveCaseInsensitive(mergedObj, key, newVal);
            }

            TItem updatedItem = DscJsonHelpers.DeserializeOrThrow(mergedObj, ItemTypeInfo);
            list[idx] = updatedItem;
            WriteListToNode(doc.RedirectorNode, list);
            return (true, (BuildPresentState(updatedItem, echoedPath), diff));
        });
    }

    public void Delete(string configPath, JsonObject rawInput)
    {
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscTypeInfo);
        TDsc target = DscJsonHelpers.DeserializeOrThrow(canonical, DscTypeInfo);
        ValidateKey(target);

        _ = ConfigFileStore.Mutate(configPath, doc =>
        {
            List<TItem> list = GetList(doc.Options);
            int idx = FindIndex(list, target);
            if (idx < 0)
            {
                return (false, false);
            }

            list.RemoveAt(idx);
            WriteListToNode(doc.RedirectorNode, list);
            return (true, true);
        });
    }

    public IReadOnlyList<JsonObject> Export(string configPath, JsonObject rawInput, bool echoConfigPath)
    {
        if (rawInput.Count > 0)
        {
            _ = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscTypeInfo);
        }

        ConfigDocument doc = ConfigFileStore.Load(configPath);
        string? echoedPath = echoConfigPath ? configPath : null;
        return GetList(doc.Options)
            .Select(item => BuildPresentState(item, echoedPath))
            .ToList();
    }

    public JsonObject GetSchema()
        => DscSchemaGenerator.GenerateSchema(
            DscTypeInfo,
            SchemaTitle,
            SchemaDescription,
            RequiredKeyProperties);

    private HashSet<string> BuildIgnoredKeysForMatchedItem()
    {
        var ignored = new HashSet<string>(MetaKeys, StringComparer.OrdinalIgnoreCase);
        foreach (string key in IdentityKeyProperties)
        {
            ignored.Add(key);
        }

        return ignored;
    }

    private JsonObject NormalizeDesiredForCompare(JsonObject canonical, TDsc desired)
    {
        JsonObject norm = DscJsonHelpers.SerializeToObject(desired, DscTypeInfo);
        // Ensure explicitly specified null properties are retained for diffing/clearing.
        foreach (KeyValuePair<string, JsonNode?> kvp in canonical)
        {
            if (kvp.Value is null && !norm.ContainsKey(kvp.Key))
            {
                norm[kvp.Key] = null;
            }
        }

        return norm;
    }

    private JsonObject BuildPresentState(TItem item, string? configPath)
    {
        JsonObject obj = DscJsonHelpers.SerializeToObject(item, ItemTypeInfo);
        var result = new JsonObject();
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            result["ConfigPath"] = configPath;
        }

        result["_exist"] = true;
        foreach (KeyValuePair<string, JsonNode?> kvp in obj)
        {
            result[kvp.Key] = kvp.Value?.DeepClone();
        }

        return result;
    }

    private void WriteListToNode(JsonObject redirectorNode, List<TItem> items)
    {
        var arr = new JsonArray();
        foreach (TItem item in items)
        {
            arr.Add(JsonSerializer.SerializeToNode(item, ItemTypeInfo));
        }

        DscJsonHelpers.SetOrRemoveCaseInsensitive(redirectorNode, ArrayPropertyName, arr);
    }

    private static JsonObject StripMetaKeys(JsonObject canonical)
    {
        var copy = new JsonObject();
        foreach (KeyValuePair<string, JsonNode?> kvp in canonical)
        {
            if (!MetaKeys.Contains(kvp.Key))
            {
                copy[kvp.Key] = kvp.Value?.DeepClone();
            }
        }

        return copy;
    }

    private TItem? FindItem(List<TItem> items, TDsc query)
    {
        int idx = FindIndex(items, query);
        return idx >= 0 ? items[idx] : null;
    }

    private int FindIndex(List<TItem> items, TDsc query)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (MatchesKey(items[i], query))
            {
                return i;
            }
        }

        return -1;
    }
}

internal sealed class PackageDscHandler : ListItemDscHandler<DscPackageResource, PackageMappingConfig>
{
    public override string CliName => "package";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/Package";
    protected override string ArrayPropertyName => nameof(RedirectorOptions.Packages);
    protected override JsonTypeInfo<DscPackageResource> DscTypeInfo => DscJsonContext.Default.DscPackageResource;
    protected override JsonTypeInfo<PackageMappingConfig> ItemTypeInfo => DscJsonContext.Default.PackageMappingConfig;
    protected override IReadOnlyList<string> RequiredKeyProperties => ["PackageIdentifier"];
    protected override IReadOnlySet<string> IdentityKeyProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PackageIdentifier" };
    protected override string SchemaTitle => "WinGet Local Redirector Package";
    protected override string SchemaDescription => "Manages an individual Azure Pipelines package mapping in Redirector.Packages.";

    protected override List<PackageMappingConfig> GetList(RedirectorOptions options) => options.Packages;
    protected override bool? GetDesiredExist(DscPackageResource input) => input.Exist;

    protected override void ValidateKey(DscPackageResource input)
    {
        if (string.IsNullOrWhiteSpace(input.PackageIdentifier))
        {
            throw new DscException(DscExitCodes.InvalidInput, "Property 'PackageIdentifier' is required.");
        }
    }

    protected override bool MatchesKey(PackageMappingConfig item, DscPackageResource input)
        => string.Equals(item.PackageIdentifier.Trim(), input.PackageIdentifier.Trim(), StringComparison.OrdinalIgnoreCase);

    protected override JsonObject BuildAbsentState(DscPackageResource input, string? configPath)
    {
        var obj = new JsonObject();
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            obj["ConfigPath"] = configPath;
        }

        obj["_exist"] = false;
        obj["PackageIdentifier"] = input.PackageIdentifier;
        return obj;
    }
}

internal sealed class PipelineSourceDscHandler : ListItemDscHandler<DscPipelineSourceResource, PipelineSourceConfig>
{
    public override string CliName => "pipeline-source";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/PipelineSource";
    protected override string ArrayPropertyName => nameof(RedirectorOptions.PipelineSources);
    protected override JsonTypeInfo<DscPipelineSourceResource> DscTypeInfo => DscJsonContext.Default.DscPipelineSourceResource;
    protected override JsonTypeInfo<PipelineSourceConfig> ItemTypeInfo => DscJsonContext.Default.PipelineSourceConfig;
    protected override IReadOnlyList<string> RequiredKeyProperties => ["Project", "DefinitionId", "ManifestArtifactName"];
    protected override IReadOnlySet<string> IdentityKeyProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Organization",
        "Project",
        "DefinitionId",
        "ManifestArtifactName",
        "ManifestRootPath",
        "Branch",
    };
    protected override string SchemaTitle => "WinGet Local Redirector Pipeline Source";
    protected override string SchemaDescription => "Manages an individual Azure Pipelines manifest auto-discovery source in Redirector.PipelineSources.";

    protected override List<PipelineSourceConfig> GetList(RedirectorOptions options) => options.PipelineSources;
    protected override bool? GetDesiredExist(DscPipelineSourceResource input) => input.Exist;

    protected override void ValidateKey(DscPipelineSourceResource input)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
        {
            throw new DscException(DscExitCodes.InvalidInput, "Property 'Project' is required.");
        }

        if (input.DefinitionId <= 0)
        {
            throw new DscException(DscExitCodes.InvalidInput, "Property 'DefinitionId' must be greater than 0.");
        }

        if (string.IsNullOrWhiteSpace(input.ManifestArtifactName))
        {
            throw new DscException(DscExitCodes.InvalidInput, "Property 'ManifestArtifactName' is required.");
        }
    }

    protected override bool MatchesKey(PipelineSourceConfig item, DscPipelineSourceResource input)
        => DscJsonHelpers.EqualsOrgIgnoreCase(item.Organization, input.Organization)
            && string.Equals(item.Project.Trim(), input.Project.Trim(), StringComparison.OrdinalIgnoreCase)
            && item.DefinitionId == input.DefinitionId
            && string.Equals(item.ManifestArtifactName.Trim(), input.ManifestArtifactName.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                DscJsonHelpers.NormalizeManifestRootPath(item.ManifestRootPath),
                DscJsonHelpers.NormalizeManifestRootPath(input.ManifestRootPath),
                StringComparison.OrdinalIgnoreCase)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.Branch, input.Branch);

    protected override JsonObject BuildAbsentState(DscPipelineSourceResource input, string? configPath)
    {
        var obj = new JsonObject();
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            obj["ConfigPath"] = configPath;
        }

        obj["_exist"] = false;
        if (!string.IsNullOrWhiteSpace(input.Organization))
        {
            obj["Organization"] = input.Organization;
        }

        obj["Project"] = input.Project;
        obj["DefinitionId"] = input.DefinitionId;
        obj["ManifestArtifactName"] = input.ManifestArtifactName;
        if (!string.IsNullOrWhiteSpace(input.ManifestRootPath))
        {
            obj["ManifestRootPath"] = input.ManifestRootPath;
        }

        if (!string.IsNullOrWhiteSpace(input.Branch))
        {
            obj["Branch"] = input.Branch;
        }

        return obj;
    }
}

internal sealed class FeedPackageDscHandler : ListItemDscHandler<DscFeedPackageResource, FeedPackageConfig>
{
    public override string CliName => "feed-package";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/FeedPackage";
    protected override string ArrayPropertyName => nameof(RedirectorOptions.FeedPackages);
    protected override JsonTypeInfo<DscFeedPackageResource> DscTypeInfo => DscJsonContext.Default.DscFeedPackageResource;
    protected override JsonTypeInfo<FeedPackageConfig> ItemTypeInfo => DscJsonContext.Default.FeedPackageConfig;
    protected override IReadOnlyList<string> RequiredKeyProperties => ["PackageIdentifier"];
    protected override IReadOnlySet<string> IdentityKeyProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PackageIdentifier" };
    protected override string SchemaTitle => "WinGet Local Redirector Feed Package";
    protected override string SchemaDescription => "Manages an individual Azure Artifacts feed package mapping in Redirector.FeedPackages.";

    protected override List<FeedPackageConfig> GetList(RedirectorOptions options) => options.FeedPackages;
    protected override bool? GetDesiredExist(DscFeedPackageResource input) => input.Exist;

    protected override void ValidateKey(DscFeedPackageResource input)
    {
        if (string.IsNullOrWhiteSpace(input.PackageIdentifier))
        {
            throw new DscException(DscExitCodes.InvalidInput, "Property 'PackageIdentifier' is required.");
        }
    }

    protected override bool MatchesKey(FeedPackageConfig item, DscFeedPackageResource input)
        => string.Equals(item.PackageIdentifier.Trim(), input.PackageIdentifier.Trim(), StringComparison.OrdinalIgnoreCase);

    protected override JsonObject BuildAbsentState(DscFeedPackageResource input, string? configPath)
    {
        var obj = new JsonObject();
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            obj["ConfigPath"] = configPath;
        }

        obj["_exist"] = false;
        obj["PackageIdentifier"] = input.PackageIdentifier;
        return obj;
    }
}

internal sealed class FeedSourceDscHandler : ListItemDscHandler<DscFeedSourceResource, FeedSourceConfig>
{
    public override string CliName => "feed-source";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/FeedSource";
    protected override string ArrayPropertyName => nameof(RedirectorOptions.FeedSources);
    protected override JsonTypeInfo<DscFeedSourceResource> DscTypeInfo => DscJsonContext.Default.DscFeedSourceResource;
    protected override JsonTypeInfo<FeedSourceConfig> ItemTypeInfo => DscJsonContext.Default.FeedSourceConfig;
    protected override IReadOnlyList<string> RequiredKeyProperties => ["Feed"];
    protected override IReadOnlySet<string> IdentityKeyProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Organization",
        "Project",
        "Feed",
        "Protocol",
        "PackageNameQuery",
        "PackageNamePattern",
        "VersionPattern",
        "ExcludeVersionPattern",
        "VersionFilterRegex",
    };
    protected override string SchemaTitle => "WinGet Local Redirector Feed Source";
    protected override string SchemaDescription => "Manages an individual Azure Artifacts feed auto-discovery source in Redirector.FeedSources.";

    protected override List<FeedSourceConfig> GetList(RedirectorOptions options) => options.FeedSources;
    protected override bool? GetDesiredExist(DscFeedSourceResource input) => input.Exist;

    protected override void ValidateKey(DscFeedSourceResource input)
    {
        if (string.IsNullOrWhiteSpace(input.Feed))
        {
            throw new DscException(DscExitCodes.InvalidInput, "Property 'Feed' is required.");
        }
    }

    protected override bool MatchesKey(FeedSourceConfig item, DscFeedSourceResource input)
        => DscJsonHelpers.EqualsOrgIgnoreCase(item.Organization, input.Organization)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.Project, input.Project)
            && string.Equals(item.Feed.Trim(), input.Feed.Trim(), StringComparison.OrdinalIgnoreCase)
            && item.Protocol == (input.Protocol ?? FeedProtocol.Auto)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.PackageNameQuery, input.PackageNameQuery)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.PackageNamePattern, input.PackageNamePattern)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.VersionPattern, input.VersionPattern)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.ExcludeVersionPattern, input.ExcludeVersionPattern)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.VersionFilterRegex, input.VersionFilterRegex);

    protected override JsonObject BuildAbsentState(DscFeedSourceResource input, string? configPath)
    {
        var obj = new JsonObject();
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            obj["ConfigPath"] = configPath;
        }

        obj["_exist"] = false;
        if (!string.IsNullOrWhiteSpace(input.Organization))
        {
            obj["Organization"] = input.Organization;
        }

        if (!string.IsNullOrWhiteSpace(input.Project))
        {
            obj["Project"] = input.Project;
        }

        obj["Feed"] = input.Feed;
        if (input.Protocol is not null)
        {
            obj["Protocol"] = input.Protocol.Value.ToString();
        }

        if (!string.IsNullOrWhiteSpace(input.PackageNameQuery))
        {
            obj["PackageNameQuery"] = input.PackageNameQuery;
        }

        if (!string.IsNullOrWhiteSpace(input.PackageNamePattern))
        {
            obj["PackageNamePattern"] = input.PackageNamePattern;
        }

        if (!string.IsNullOrWhiteSpace(input.VersionPattern))
        {
            obj["VersionPattern"] = input.VersionPattern;
        }

        if (!string.IsNullOrWhiteSpace(input.ExcludeVersionPattern))
        {
            obj["ExcludeVersionPattern"] = input.ExcludeVersionPattern;
        }

        if (!string.IsNullOrWhiteSpace(input.VersionFilterRegex))
        {
            obj["VersionFilterRegex"] = input.VersionFilterRegex;
        }

        return obj;
    }
}

internal sealed class GitHubPackageDscHandler : ListItemDscHandler<DscGitHubPackageResource, GitHubPackageConfig>
{
    public override string CliName => "github-package";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/GitHubPackage";
    protected override string ArrayPropertyName => nameof(RedirectorOptions.GitHubPackages);
    protected override JsonTypeInfo<DscGitHubPackageResource> DscTypeInfo => DscJsonContext.Default.DscGitHubPackageResource;
    protected override JsonTypeInfo<GitHubPackageConfig> ItemTypeInfo => DscJsonContext.Default.GitHubPackageConfig;
    protected override IReadOnlyList<string> RequiredKeyProperties => ["PackageIdentifier"];
    protected override IReadOnlySet<string> IdentityKeyProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PackageIdentifier" };
    protected override string SchemaTitle => "WinGet Local Redirector GitHub Package";
    protected override string SchemaDescription => "Manages an individual GitHub Releases package mapping in Redirector.GitHubPackages.";

    protected override List<GitHubPackageConfig> GetList(RedirectorOptions options) => options.GitHubPackages;
    protected override bool? GetDesiredExist(DscGitHubPackageResource input) => input.Exist;

    protected override void ValidateKey(DscGitHubPackageResource input)
    {
        if (string.IsNullOrWhiteSpace(input.PackageIdentifier))
        {
            throw new DscException(DscExitCodes.InvalidInput, "Property 'PackageIdentifier' is required.");
        }
    }

    protected override bool MatchesKey(GitHubPackageConfig item, DscGitHubPackageResource input)
        => string.Equals(item.PackageIdentifier.Trim(), input.PackageIdentifier.Trim(), StringComparison.OrdinalIgnoreCase);

    protected override JsonObject BuildAbsentState(DscGitHubPackageResource input, string? configPath)
    {
        var obj = new JsonObject();
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            obj["ConfigPath"] = configPath;
        }

        obj["_exist"] = false;
        obj["PackageIdentifier"] = input.PackageIdentifier;
        return obj;
    }
}

internal sealed class GitHubSourceDscHandler : ListItemDscHandler<DscGitHubSourceResource, GitHubSourceConfig>
{
    public override string CliName => "github-source";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/GitHubSource";
    protected override string ArrayPropertyName => nameof(RedirectorOptions.GitHubSources);
    protected override JsonTypeInfo<DscGitHubSourceResource> DscTypeInfo => DscJsonContext.Default.DscGitHubSourceResource;
    protected override JsonTypeInfo<GitHubSourceConfig> ItemTypeInfo => DscJsonContext.Default.GitHubSourceConfig;
    protected override IReadOnlyList<string> RequiredKeyProperties => ["Repository"];
    protected override IReadOnlySet<string> IdentityKeyProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Repository",
        "ApiBaseUrl",
        "TagPattern",
        "ExcludeTagPattern",
        "TagRegex",
        "ReleaseNamePattern",
        "TargetBranch",
    };
    protected override string SchemaTitle => "WinGet Local Redirector GitHub Source";
    protected override string SchemaDescription => "Manages an individual GitHub Releases auto-discovery source in Redirector.GitHubSources.";

    protected override List<GitHubSourceConfig> GetList(RedirectorOptions options) => options.GitHubSources;
    protected override bool? GetDesiredExist(DscGitHubSourceResource input) => input.Exist;

    protected override void ValidateKey(DscGitHubSourceResource input)
    {
        if (!RedirectorOptionsValidator.IsValidGitHubRepository(input.Repository))
        {
            throw new DscException(DscExitCodes.InvalidInput, "Property 'Repository' is required in 'owner/repo' format.");
        }
    }

    protected override bool MatchesKey(GitHubSourceConfig item, DscGitHubSourceResource input)
        => string.Equals(item.Repository.Trim(), input.Repository.Trim(), StringComparison.OrdinalIgnoreCase)
            && DscJsonHelpers.EqualsOrgIgnoreCase(item.ApiBaseUrl, input.ApiBaseUrl)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.TagPattern, input.TagPattern)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.ExcludeTagPattern, input.ExcludeTagPattern)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.TagRegex, input.TagRegex)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.ReleaseNamePattern, input.ReleaseNamePattern)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.TargetBranch, input.TargetBranch);

    protected override JsonObject BuildAbsentState(DscGitHubSourceResource input, string? configPath)
    {
        var obj = new JsonObject();
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            obj["ConfigPath"] = configPath;
        }

        obj["_exist"] = false;
        obj["Repository"] = input.Repository;
        if (!string.IsNullOrWhiteSpace(input.ApiBaseUrl))
        {
            obj["ApiBaseUrl"] = input.ApiBaseUrl;
        }

        if (!string.IsNullOrWhiteSpace(input.TagPattern))
        {
            obj["TagPattern"] = input.TagPattern;
        }

        if (!string.IsNullOrWhiteSpace(input.ExcludeTagPattern))
        {
            obj["ExcludeTagPattern"] = input.ExcludeTagPattern;
        }

        if (!string.IsNullOrWhiteSpace(input.TagRegex))
        {
            obj["TagRegex"] = input.TagRegex;
        }

        if (!string.IsNullOrWhiteSpace(input.ReleaseNamePattern))
        {
            obj["ReleaseNamePattern"] = input.ReleaseNamePattern;
        }

        if (!string.IsNullOrWhiteSpace(input.TargetBranch))
        {
            obj["TargetBranch"] = input.TargetBranch;
        }

        return obj;
    }
}
