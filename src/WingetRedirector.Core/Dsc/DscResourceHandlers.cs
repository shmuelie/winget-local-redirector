using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Shmuelie.Dsc.Hosting;
using Shmuelie.Dsc.Json;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Core.Dsc;

internal abstract class RedirectorDscHandlerBase(string defaultConfigPath) : IDscResourceHandler
{
    protected const string ConfigDocumentSchemaUri = "https://aka.ms/dsc/schemas/v3/bundled/config/document.json";

    protected string DefaultConfigPath { get; } = defaultConfigPath;

    public abstract string ResourceType { get; }
    public abstract string CommandName { get; }
    public abstract string Description { get; }
    public abstract IReadOnlyList<string> Tags { get; }
    public abstract DscResourceCapabilities Capabilities { get; }
    public virtual bool ImplementsPretest => true;
    public virtual bool HandlesExist => false;
    public abstract string JsonSchemaText { get; }

    public abstract Task<DscGetResponse> GetAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken);
    public abstract Task<DscTestResponse> TestAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken);
    public abstract Task<DscSetResponse> SetAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken);

    public virtual Task DeleteAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
        => throw new DscResourceUnsupportedException($"Resource '{ResourceType}' does not support delete.");

    public abstract Task<DscConfigurationDocument> ExportAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken);

    protected DscConfigurationDocument BuildExportDocument(IReadOnlyList<JsonObject> instances)
    {
        List<DscConfigurationResource> resources = new(instances.Count);
        for (int i = 0; i < instances.Count; i++)
        {
            resources.Add(new DscConfigurationResource
            {
                Name = $"{CommandName}-{i + 1}",
                Type = ResourceType,
                Properties = DscJsonHelpers.ToJsonElement(instances[i]),
            });
        }

        return new DscConfigurationDocument
        {
            Schema = ConfigDocumentSchemaUri,
            Resources = resources,
        };
    }
}

internal sealed class SettingsDscHandler(string defaultConfigPath) : RedirectorDscHandlerBase(defaultConfigPath)
{
    private static readonly IReadOnlyList<string> ResourceTags = ["WinGet", "WinGetLocalRedirector"];

    private static readonly HashSet<string> IgnoredKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ConfigPath",
        "_inDesiredState",
    };

    public override string CommandName => "settings";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/Settings";
    public override string Description => "Manages top-level Redirector scalar settings in WinGet Local Redirector appsettings.json.";
    public override IReadOnlyList<string> Tags => ResourceTags;
    public override DscResourceCapabilities Capabilities =>
        DscResourceCapabilities.Get | DscResourceCapabilities.Test | DscResourceCapabilities.Set | DscResourceCapabilities.WhatIf | DscResourceCapabilities.Export;
    public override string JsonSchemaText => DscSettingsResource.JsonSchema;

    public override Task<DscGetResponse> GetAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        (string configPath, bool echoConfigPath) = DscJsonHelpers.ResolveConfigPath(rawInput, DefaultConfigPath);
        _ = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscSettingsResource);
        ConfigDocument doc = ConfigFileStore.Load(configPath);
        JsonObject state = BuildState(doc.Options, echoConfigPath ? configPath : null);
        return Task.FromResult(new DscGetResponse { ActualState = DscJsonHelpers.ToJsonElement(state) });
    }

    public override Task<DscTestResponse> TestAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        (string configPath, bool echoConfigPath) = DscJsonHelpers.ResolveConfigPath(rawInput, DefaultConfigPath);
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscSettingsResource);
        DscSettingsResource desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscJsonContext.Default.DscSettingsResource);
        JsonObject desiredNorm = DscJsonHelpers.SerializeToObject(desired, DscJsonContext.Default.DscSettingsResource);

        ConfigDocument doc = ConfigFileStore.Load(configPath);
        JsonObject actual = BuildState(doc.Options, echoConfigPath ? configPath : null);

        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);
        List<string> diff = DscJsonHelpers.ComputeDiff(desiredNorm, actual, specifiedKeys, IgnoredKeys);
        bool inDesiredState = diff.Count == 0;
        actual["_inDesiredState"] = inDesiredState;

        return Task.FromResult(new DscTestResponse
        {
            DesiredState = DscJsonHelpers.ToJsonElement(desiredNorm),
            ActualState = DscJsonHelpers.ToJsonElement(actual),
            InDesiredState = inDesiredState,
            DifferingProperties = diff,
        });
    }

    public override Task<DscSetResponse> SetAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        (string configPath, bool echoConfigPath) = DscJsonHelpers.ResolveConfigPath(rawInput, DefaultConfigPath);
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscSettingsResource);
        DscSettingsResource desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscJsonContext.Default.DscSettingsResource);
        JsonObject desiredNorm = DscJsonHelpers.SerializeToObject(desired, DscJsonContext.Default.DscSettingsResource);
        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);
        bool whatIf = context.ExecutionType == DscExecutionKind.WhatIf;

        (JsonObject before, JsonObject after, List<string> diff) = ConfigFileStore.Mutate(configPath, doc =>
        {
            JsonObject actualBefore = BuildState(doc.Options, echoConfigPath ? configPath : null);
            List<string> changed = DscJsonHelpers.ComputeDiff(desiredNorm, actualBefore, specifiedKeys, IgnoredKeys);
            if (changed.Count == 0)
            {
                return (false, (actualBefore, actualBefore, changed));
            }

            foreach (string key in changed)
            {
                desiredNorm.TryGetPropertyValue(key, out JsonNode? newVal);
                DscJsonHelpers.SetOrRemoveCaseInsensitive(doc.RedirectorNode, key, newVal);
            }

            RedirectorOptions updated = ConfigFileStore.DeserializeOptions(doc.RedirectorNode, configPath);
            JsonObject actualAfter = BuildState(updated, echoConfigPath ? configPath : null);
            return (true, (actualBefore, actualAfter, changed));
        }, whatIf);

        return Task.FromResult(new DscSetResponse
        {
            BeforeState = DscJsonHelpers.ToJsonElement(before),
            AfterState = DscJsonHelpers.ToJsonElement(after),
            ChangedProperties = diff,
        });
    }

    public override async Task<DscConfigurationDocument> ExportAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        DscGetResponse state = await GetAsync(properties, context, cancellationToken).ConfigureAwait(false);
        return new DscConfigurationDocument
        {
            Schema = ConfigDocumentSchemaUri,
            Resources =
            [
                new DscConfigurationResource
                {
                    Name = $"{CommandName}-1",
                    Type = ResourceType,
                    Properties = state.ActualState,
                },
            ],
        };
    }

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
            HttpsCertificate = options.HttpsCertificate?.Clone(),
        };
        return DscJsonHelpers.SerializeToObject(state, DscJsonContext.Default.DscSettingsResource);
    }
}

internal sealed class ConfigDscHandler(string defaultConfigPath) : RedirectorDscHandlerBase(defaultConfigPath)
{
    private static readonly IReadOnlyList<string> ResourceTags = ["WinGet", "WinGetLocalRedirector"];

    private static readonly HashSet<string> IgnoredKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ConfigPath",
        "_inDesiredState",
    };

    public override string CommandName => "config";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/Config";
    public override string Description => "Manages the complete Redirector configuration section in WinGet Local Redirector appsettings.json.";
    public override IReadOnlyList<string> Tags => ResourceTags;
    public override DscResourceCapabilities Capabilities =>
        DscResourceCapabilities.Get | DscResourceCapabilities.Test | DscResourceCapabilities.Set | DscResourceCapabilities.WhatIf | DscResourceCapabilities.Export;
    public override string JsonSchemaText => DscConfigResource.JsonSchema;

    public override Task<DscGetResponse> GetAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        (string configPath, bool echoConfigPath) = DscJsonHelpers.ResolveConfigPath(rawInput, DefaultConfigPath);
        _ = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscConfigResource);
        ConfigDocument doc = ConfigFileStore.Load(configPath);
        JsonObject state = BuildState(doc.Options, echoConfigPath ? configPath : null);
        return Task.FromResult(new DscGetResponse { ActualState = DscJsonHelpers.ToJsonElement(state) });
    }

    public override Task<DscTestResponse> TestAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        (string configPath, bool echoConfigPath) = DscJsonHelpers.ResolveConfigPath(rawInput, DefaultConfigPath);
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscConfigResource);
        DscConfigResource desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscJsonContext.Default.DscConfigResource);
        JsonObject desiredNorm = DscJsonHelpers.SerializeToObject(desired, DscJsonContext.Default.DscConfigResource);

        ConfigDocument doc = ConfigFileStore.Load(configPath);
        JsonObject actual = BuildState(doc.Options, echoConfigPath ? configPath : null);

        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);
        List<string> diff = DscJsonHelpers.ComputeDiff(desiredNorm, actual, specifiedKeys, IgnoredKeys);
        bool inDesiredState = diff.Count == 0;
        actual["_inDesiredState"] = inDesiredState;

        return Task.FromResult(new DscTestResponse
        {
            DesiredState = DscJsonHelpers.ToJsonElement(desiredNorm),
            ActualState = DscJsonHelpers.ToJsonElement(actual),
            InDesiredState = inDesiredState,
            DifferingProperties = diff,
        });
    }

    public override Task<DscSetResponse> SetAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        (string configPath, bool echoConfigPath) = DscJsonHelpers.ResolveConfigPath(rawInput, DefaultConfigPath);
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscConfigResource);
        DscConfigResource desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscJsonContext.Default.DscConfigResource);
        JsonObject desiredNorm = DscJsonHelpers.SerializeToObject(desired, DscJsonContext.Default.DscConfigResource);
        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);
        bool whatIf = context.ExecutionType == DscExecutionKind.WhatIf;

        (JsonObject before, JsonObject after, List<string> diff) = ConfigFileStore.Mutate(configPath, doc =>
        {
            JsonObject actualBefore = BuildState(doc.Options, echoConfigPath ? configPath : null);
            List<string> changed = DscJsonHelpers.ComputeDiff(desiredNorm, actualBefore, specifiedKeys, IgnoredKeys);
            if (changed.Count == 0)
            {
                return (false, (actualBefore, actualBefore, changed));
            }

            foreach (string key in changed)
            {
                desiredNorm.TryGetPropertyValue(key, out JsonNode? newVal);
                DscJsonHelpers.SetOrRemoveCaseInsensitive(doc.RedirectorNode, key, newVal);
            }

            RedirectorOptions updated = ConfigFileStore.DeserializeOptions(doc.RedirectorNode, configPath);
            JsonObject actualAfter = BuildState(updated, echoConfigPath ? configPath : null);
            return (true, (actualBefore, actualAfter, changed));
        }, whatIf);

        return Task.FromResult(new DscSetResponse
        {
            BeforeState = DscJsonHelpers.ToJsonElement(before),
            AfterState = DscJsonHelpers.ToJsonElement(after),
            ChangedProperties = diff,
        });
    }

    public override async Task<DscConfigurationDocument> ExportAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        DscGetResponse state = await GetAsync(properties, context, cancellationToken).ConfigureAwait(false);
        return new DscConfigurationDocument
        {
            Schema = ConfigDocumentSchemaUri,
            Resources =
            [
                new DscConfigurationResource
                {
                    Name = $"{CommandName}-1",
                    Type = ResourceType,
                    Properties = state.ActualState,
                },
            ],
        };
    }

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
            HttpsCertificate = options.HttpsCertificate?.Clone(),
            Packages = options.Packages,
            PipelineSources = options.PipelineSources,
            FeedPackages = options.FeedPackages,
            FeedSources = options.FeedSources,
            NuGetPackages = options.NuGetPackages,
            NuGetSources = options.NuGetSources,
            GitHubPackages = options.GitHubPackages,
            GitHubSources = options.GitHubSources,
        };
        return DscJsonHelpers.SerializeToObject(state, DscJsonContext.Default.DscConfigResource);
    }
}

internal abstract class ListItemDscHandler<TDsc, TItem>(string defaultConfigPath) : RedirectorDscHandlerBase(defaultConfigPath)
    where TDsc : class, IDscJsonSchemaProvider
    where TItem : class
{
    private static readonly HashSet<string> MetaKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ConfigPath",
        "_exist",
        "_inDesiredState",
    };

    public override DscResourceCapabilities Capabilities =>
        DscResourceCapabilities.Get | DscResourceCapabilities.Test | DscResourceCapabilities.Set | DscResourceCapabilities.WhatIf | DscResourceCapabilities.Delete | DscResourceCapabilities.Export;
    public override bool HandlesExist => true;
    public override string JsonSchemaText => TDsc.JsonSchema;

    protected abstract string ArrayPropertyName { get; }
    protected abstract JsonTypeInfo<TDsc> DscTypeInfo { get; }
    protected abstract JsonTypeInfo<TItem> ItemTypeInfo { get; }
    protected abstract IReadOnlySet<string> IdentityKeyProperties { get; }

    protected abstract List<TItem> GetList(RedirectorOptions options);
    protected abstract void ValidateKey(TDsc input);
    protected abstract bool MatchesKey(TItem item, TDsc input);
    protected abstract bool? GetDesiredExist(TDsc input);
    protected abstract JsonObject BuildAbsentState(TDsc input, string? configPath);

    public override Task<DscGetResponse> GetAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        (string configPath, bool echoConfigPath) = DscJsonHelpers.ResolveConfigPath(rawInput, DefaultConfigPath);
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscTypeInfo);
        TDsc query = DscJsonHelpers.DeserializeOrThrow(canonical, DscTypeInfo);
        ValidateKey(query);

        ConfigDocument doc = ConfigFileStore.Load(configPath);
        TItem? existing = FindItem(GetList(doc.Options), query);
        JsonObject state = existing is null
            ? BuildAbsentState(query, echoConfigPath ? configPath : null)
            : BuildPresentState(existing, echoConfigPath ? configPath : null);
        return Task.FromResult(new DscGetResponse { ActualState = DscJsonHelpers.ToJsonElement(state) });
    }

    public override Task<DscTestResponse> TestAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        (string configPath, bool echoConfigPath) = DscJsonHelpers.ResolveConfigPath(rawInput, DefaultConfigPath);
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscTypeInfo);
        TDsc desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscTypeInfo);
        ValidateKey(desired);

        bool wantExist = GetDesiredExist(desired) ?? true;
        ConfigDocument doc = ConfigFileStore.Load(configPath);
        TItem? existing = FindItem(GetList(doc.Options), desired);
        string? echoedPath = echoConfigPath ? configPath : null;
        JsonObject desiredNorm = NormalizeDesiredForCompare(canonical, desired);

        if (!wantExist)
        {
            if (existing is null)
            {
                JsonObject absent = BuildAbsentState(desired, echoedPath);
                absent["_inDesiredState"] = true;
                return Task.FromResult(new DscTestResponse
                {
                    DesiredState = DscJsonHelpers.ToJsonElement(desiredNorm),
                    ActualState = DscJsonHelpers.ToJsonElement(absent),
                    InDesiredState = true,
                    DifferingProperties = [],
                });
            }

            JsonObject present = BuildPresentState(existing, echoedPath);
            present["_inDesiredState"] = false;
            return Task.FromResult(new DscTestResponse
            {
                DesiredState = DscJsonHelpers.ToJsonElement(desiredNorm),
                ActualState = DscJsonHelpers.ToJsonElement(present),
                InDesiredState = false,
                DifferingProperties = ["_exist"],
            });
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

            return Task.FromResult(new DscTestResponse
            {
                DesiredState = DscJsonHelpers.ToJsonElement(desiredNorm),
                ActualState = DscJsonHelpers.ToJsonElement(absent),
                InDesiredState = false,
                DifferingProperties = missingDiff,
            });
        }

        JsonObject actual = BuildPresentState(existing, echoedPath);
        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);
        List<string> diff = DscJsonHelpers.ComputeDiff(desiredNorm, actual, specifiedKeys, BuildIgnoredKeysForMatchedItem());
        bool inDesiredState = diff.Count == 0;
        actual["_inDesiredState"] = inDesiredState;

        return Task.FromResult(new DscTestResponse
        {
            DesiredState = DscJsonHelpers.ToJsonElement(desiredNorm),
            ActualState = DscJsonHelpers.ToJsonElement(actual),
            InDesiredState = inDesiredState,
            DifferingProperties = diff,
        });
    }

    public override Task<DscSetResponse> SetAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        (string configPath, bool echoConfigPath) = DscJsonHelpers.ResolveConfigPath(rawInput, DefaultConfigPath);
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscTypeInfo);
        TDsc desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscTypeInfo);
        ValidateKey(desired);

        bool wantExist = GetDesiredExist(desired) ?? true;
        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);
        string? echoedPath = echoConfigPath ? configPath : null;
        bool whatIf = context.ExecutionType == DscExecutionKind.WhatIf;

        (JsonObject before, JsonObject after, List<string> diff) = ConfigFileStore.Mutate(configPath, doc =>
        {
            List<TItem> list = GetList(doc.Options);
            int idx = FindIndex(list, desired);

            if (!wantExist)
            {
                if (idx < 0)
                {
                    JsonObject absent = BuildAbsentState(desired, echoedPath);
                    return (false, (absent, absent, new List<string>()));
                }

                JsonObject presentBefore = BuildPresentState(list[idx], echoedPath);
                list.RemoveAt(idx);
                WriteListToNode(doc.RedirectorNode, list);
                return (true, (presentBefore, BuildAbsentState(desired, echoedPath), new List<string> { "_exist" }));
            }

            if (idx < 0)
            {
                JsonObject absentBefore = BuildAbsentState(desired, echoedPath);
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

                return (true, (absentBefore, BuildPresentState(newItem, echoedPath), addedDiff));
            }

            TItem existing = list[idx];
            JsonObject actualBefore = BuildPresentState(existing, echoedPath);
            JsonObject desiredNorm = NormalizeDesiredForCompare(canonical, desired);
            List<string> changed = DscJsonHelpers.ComputeDiff(desiredNorm, actualBefore, specifiedKeys, BuildIgnoredKeysForMatchedItem());
            if (changed.Count == 0)
            {
                return (false, (actualBefore, actualBefore, changed));
            }

            JsonObject mergedObj = DscJsonHelpers.SerializeToObject(existing, ItemTypeInfo);
            foreach (string key in changed)
            {
                desiredNorm.TryGetPropertyValue(key, out JsonNode? newVal);
                DscJsonHelpers.SetOrRemoveCaseInsensitive(mergedObj, key, newVal);
            }

            TItem updatedItem = DscJsonHelpers.DeserializeOrThrow(mergedObj, ItemTypeInfo);
            list[idx] = updatedItem;
            WriteListToNode(doc.RedirectorNode, list);
            return (true, (actualBefore, BuildPresentState(updatedItem, echoedPath), changed));
        }, whatIf);

        return Task.FromResult(new DscSetResponse
        {
            BeforeState = DscJsonHelpers.ToJsonElement(before),
            AfterState = DscJsonHelpers.ToJsonElement(after),
            ChangedProperties = diff,
        });
    }

    public override Task DeleteAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        (string configPath, _) = DscJsonHelpers.ResolveConfigPath(rawInput, DefaultConfigPath);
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

        return Task.CompletedTask;
    }

    public override Task<DscConfigurationDocument> ExportAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        (string configPath, bool echoConfigPath) = DscJsonHelpers.ResolveConfigPath(rawInput, DefaultConfigPath);
        if (rawInput.Count > 0)
        {
            _ = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscTypeInfo);
        }

        ConfigDocument doc = ConfigFileStore.Load(configPath);
        string? echoedPath = echoConfigPath ? configPath : null;
        List<JsonObject> instances = GetList(doc.Options)
            .Select(item => BuildPresentState(item, echoedPath))
            .ToList();
        return Task.FromResult(BuildExportDocument(instances));
    }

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

internal sealed class StartupDscHandler(
    string defaultConfigPath,
    IStartupTaskService? startupTaskService = null) : RedirectorDscHandlerBase(defaultConfigPath)
{
    private static readonly IReadOnlyList<string> ResourceTags = ["WinGet", "WinGetLocalRedirector", "Startup"];

    private static readonly HashSet<string> IgnoredKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "State",
        "_inDesiredState",
    };

    private readonly IStartupTaskService _startupTaskService = startupTaskService ?? new WindowsStartupTaskService();

    public override string CommandName => "startup";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/Startup";
    public override string Description => "Manages automatic startup with Windows via the MSIX StartupTask (WingetLocalRedirectorTray).";
    public override IReadOnlyList<string> Tags => ResourceTags;
    public override DscResourceCapabilities Capabilities =>
        DscResourceCapabilities.Get | DscResourceCapabilities.Test | DscResourceCapabilities.Set | DscResourceCapabilities.WhatIf | DscResourceCapabilities.Export;
    public override string JsonSchemaText => DscStartupResource.JsonSchema;

    public override async Task<DscGetResponse> GetAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        if (rawInput.Count > 0)
        {
            _ = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscStartupResource);
        }

        AppStartupState state = await _startupTaskService.GetStateAsync(cancellationToken).ConfigureAwait(false);
        return new DscGetResponse { ActualState = DscJsonHelpers.ToJsonElement(BuildState(state)) };
    }

    public override async Task<DscTestResponse> TestAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscStartupResource);
        DscStartupResource desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscJsonContext.Default.DscStartupResource);
        JsonObject desiredNorm = DscJsonHelpers.SerializeToObject(desired, DscJsonContext.Default.DscStartupResource);

        AppStartupState state = await _startupTaskService.GetStateAsync(cancellationToken).ConfigureAwait(false);
        JsonObject actual = BuildState(state);

        var specifiedKeys = new HashSet<string>(canonical.Select(kvp => kvp.Key), StringComparer.Ordinal);
        List<string> diff = DscJsonHelpers.ComputeDiff(desiredNorm, actual, specifiedKeys, IgnoredKeys);
        bool inDesiredState = diff.Count == 0;
        actual["_inDesiredState"] = inDesiredState;

        return new DscTestResponse
        {
            DesiredState = DscJsonHelpers.ToJsonElement(desiredNorm),
            ActualState = DscJsonHelpers.ToJsonElement(actual),
            InDesiredState = inDesiredState,
            DifferingProperties = diff,
        };
    }

    public override async Task<DscSetResponse> SetAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        JsonObject rawInput = DscJsonHelpers.ParseInputElement(properties);
        JsonObject canonical = DscJsonHelpers.CanonicalizeInputKeys(rawInput, DscJsonContext.Default.DscStartupResource);
        DscStartupResource desired = DscJsonHelpers.DeserializeOrThrow(canonical, DscJsonContext.Default.DscStartupResource);

        AppStartupState beforeState = await _startupTaskService.GetStateAsync(cancellationToken).ConfigureAwait(false);
        JsonObject before = BuildState(beforeState);

        if (desired.Enabled is null)
        {
            return new DscSetResponse
            {
                BeforeState = DscJsonHelpers.ToJsonElement(before),
                AfterState = DscJsonHelpers.ToJsonElement(before),
                ChangedProperties = [],
            };
        }

        bool wantEnabled = desired.Enabled.Value;
        bool currentlyEnabled = beforeState.IsEnabled();

        if (beforeState == AppStartupState.Unpackaged)
        {
            throw new InvalidOperationException(WindowsStartupTaskService.FormatMessage(beforeState, wantEnabled));
        }

        if (wantEnabled == currentlyEnabled)
        {
            return new DscSetResponse
            {
                BeforeState = DscJsonHelpers.ToJsonElement(before),
                AfterState = DscJsonHelpers.ToJsonElement(before),
                ChangedProperties = [],
            };
        }

        if (wantEnabled && beforeState is AppStartupState.DisabledByUser or AppStartupState.DisabledByPolicy)
        {
            throw new InvalidOperationException(WindowsStartupTaskService.FormatMessage(beforeState, desiredEnabled: true));
        }

        if (!wantEnabled && beforeState == AppStartupState.EnabledByPolicy)
        {
            throw new InvalidOperationException(WindowsStartupTaskService.FormatMessage(beforeState, desiredEnabled: false));
        }

        if (context.ExecutionType == DscExecutionKind.WhatIf)
        {
            AppStartupState projected = wantEnabled ? AppStartupState.Enabled : AppStartupState.Disabled;
            return new DscSetResponse
            {
                BeforeState = DscJsonHelpers.ToJsonElement(before),
                AfterState = DscJsonHelpers.ToJsonElement(BuildState(projected)),
                ChangedProperties = ["Enabled"],
            };
        }

        AppStartupState afterState = wantEnabled
            ? await _startupTaskService.EnableAsync(cancellationToken).ConfigureAwait(false)
            : await _startupTaskService.DisableAsync(cancellationToken).ConfigureAwait(false);

        if (afterState.IsEnabled() != wantEnabled)
        {
            throw new InvalidOperationException(WindowsStartupTaskService.FormatMessage(afterState, wantEnabled));
        }

        return new DscSetResponse
        {
            BeforeState = DscJsonHelpers.ToJsonElement(before),
            AfterState = DscJsonHelpers.ToJsonElement(BuildState(afterState)),
            ChangedProperties = ["Enabled"],
        };
    }

    public override async Task<DscConfigurationDocument> ExportAsync(JsonElement? properties, DscResourceContext context, CancellationToken cancellationToken)
    {
        DscGetResponse state = await GetAsync(properties, context, cancellationToken).ConfigureAwait(false);
        return new DscConfigurationDocument
        {
            Schema = ConfigDocumentSchemaUri,
            Resources =
            [
                new DscConfigurationResource
                {
                    Name = $"{CommandName}-1",
                    Type = ResourceType,
                    Properties = state.ActualState,
                },
            ],
        };
    }

    private static JsonObject BuildState(AppStartupState state)
    {
        var model = new DscStartupResource
        {
            Enabled = state.IsEnabled(),
            State = state,
        };
        return DscJsonHelpers.SerializeToObject(model, DscJsonContext.Default.DscStartupResource);
    }
}

internal sealed class PackageDscHandler(string defaultConfigPath) : ListItemDscHandler<DscPackageResource, PackageMappingConfig>(defaultConfigPath)
{
    private static readonly IReadOnlyList<string> ResourceTags = ["WinGet", "AzureDevOps", "WinGetLocalRedirector"];

    public override string CommandName => "package";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/Package";
    public override string Description => "Manages an Azure Pipelines package mapping in WinGet Local Redirector appsettings.json.";
    public override IReadOnlyList<string> Tags => ResourceTags;
    protected override string ArrayPropertyName => nameof(RedirectorOptions.Packages);
    protected override JsonTypeInfo<DscPackageResource> DscTypeInfo => DscJsonContext.Default.DscPackageResource;
    protected override JsonTypeInfo<PackageMappingConfig> ItemTypeInfo => DscJsonContext.Default.PackageMappingConfig;
    protected override IReadOnlySet<string> IdentityKeyProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PackageIdentifier" };

    protected override List<PackageMappingConfig> GetList(RedirectorOptions options) => options.Packages;
    protected override bool? GetDesiredExist(DscPackageResource input) => input.Exist;

    protected override void ValidateKey(DscPackageResource input)
    {
        if (string.IsNullOrWhiteSpace(input.PackageIdentifier))
        {
            throw new DscResourceInputException("Property 'PackageIdentifier' is required.");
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

internal sealed class PipelineSourceDscHandler(string defaultConfigPath) : ListItemDscHandler<DscPipelineSourceResource, PipelineSourceConfig>(defaultConfigPath)
{
    private static readonly IReadOnlyList<string> ResourceTags = ["WinGet", "AzureDevOps", "WinGetLocalRedirector"];

    public override string CommandName => "pipeline-source";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/PipelineSource";
    public override string Description => "Manages an Azure Pipelines manifest auto-discovery source in WinGet Local Redirector appsettings.json.";
    public override IReadOnlyList<string> Tags => ResourceTags;
    protected override string ArrayPropertyName => nameof(RedirectorOptions.PipelineSources);
    protected override JsonTypeInfo<DscPipelineSourceResource> DscTypeInfo => DscJsonContext.Default.DscPipelineSourceResource;
    protected override JsonTypeInfo<PipelineSourceConfig> ItemTypeInfo => DscJsonContext.Default.PipelineSourceConfig;
    protected override IReadOnlySet<string> IdentityKeyProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Organization",
        "Project",
        "DefinitionId",
        "ManifestArtifactName",
        "ManifestRootPath",
        "Branch",
    };

    protected override List<PipelineSourceConfig> GetList(RedirectorOptions options) => options.PipelineSources;
    protected override bool? GetDesiredExist(DscPipelineSourceResource input) => input.Exist;

    protected override void ValidateKey(DscPipelineSourceResource input)
    {
        if (string.IsNullOrWhiteSpace(input.Project))
        {
            throw new DscResourceInputException("Property 'Project' is required.");
        }

        if (input.DefinitionId <= 0)
        {
            throw new DscResourceInputException("Property 'DefinitionId' must be greater than 0.");
        }

        if (string.IsNullOrWhiteSpace(input.ManifestArtifactName))
        {
            throw new DscResourceInputException("Property 'ManifestArtifactName' is required.");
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

internal sealed class FeedPackageDscHandler(string defaultConfigPath) : ListItemDscHandler<DscFeedPackageResource, FeedPackageConfig>(defaultConfigPath)
{
    private static readonly IReadOnlyList<string> ResourceTags = ["WinGet", "AzureDevOps", "WinGetLocalRedirector"];

    public override string CommandName => "feed-package";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/FeedPackage";
    public override string Description => "Manages an Azure Artifacts feed package mapping in WinGet Local Redirector appsettings.json.";
    public override IReadOnlyList<string> Tags => ResourceTags;
    protected override string ArrayPropertyName => nameof(RedirectorOptions.FeedPackages);
    protected override JsonTypeInfo<DscFeedPackageResource> DscTypeInfo => DscJsonContext.Default.DscFeedPackageResource;
    protected override JsonTypeInfo<FeedPackageConfig> ItemTypeInfo => DscJsonContext.Default.FeedPackageConfig;
    protected override IReadOnlySet<string> IdentityKeyProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PackageIdentifier" };

    protected override List<FeedPackageConfig> GetList(RedirectorOptions options) => options.FeedPackages;
    protected override bool? GetDesiredExist(DscFeedPackageResource input) => input.Exist;

    protected override void ValidateKey(DscFeedPackageResource input)
    {
        if (string.IsNullOrWhiteSpace(input.PackageIdentifier))
        {
            throw new DscResourceInputException("Property 'PackageIdentifier' is required.");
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

internal sealed class FeedSourceDscHandler(string defaultConfigPath) : ListItemDscHandler<DscFeedSourceResource, FeedSourceConfig>(defaultConfigPath)
{
    private static readonly IReadOnlyList<string> ResourceTags = ["WinGet", "AzureDevOps", "WinGetLocalRedirector"];

    public override string CommandName => "feed-source";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/FeedSource";
    public override string Description => "Manages an Azure Artifacts feed auto-discovery source in WinGet Local Redirector appsettings.json.";
    public override IReadOnlyList<string> Tags => ResourceTags;
    protected override string ArrayPropertyName => nameof(RedirectorOptions.FeedSources);
    protected override JsonTypeInfo<DscFeedSourceResource> DscTypeInfo => DscJsonContext.Default.DscFeedSourceResource;
    protected override JsonTypeInfo<FeedSourceConfig> ItemTypeInfo => DscJsonContext.Default.FeedSourceConfig;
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

    protected override List<FeedSourceConfig> GetList(RedirectorOptions options) => options.FeedSources;
    protected override bool? GetDesiredExist(DscFeedSourceResource input) => input.Exist;

    protected override void ValidateKey(DscFeedSourceResource input)
    {
        if (string.IsNullOrWhiteSpace(input.Feed))
        {
            throw new DscResourceInputException("Property 'Feed' is required.");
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

internal sealed class GitHubPackageDscHandler(string defaultConfigPath) : ListItemDscHandler<DscGitHubPackageResource, GitHubPackageConfig>(defaultConfigPath)
{
    private static readonly IReadOnlyList<string> ResourceTags = ["WinGet", "GitHub", "WinGetLocalRedirector"];

    public override string CommandName => "github-package";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/GitHubPackage";
    public override string Description => "Manages a GitHub Releases package mapping in WinGet Local Redirector appsettings.json.";
    public override IReadOnlyList<string> Tags => ResourceTags;
    protected override string ArrayPropertyName => nameof(RedirectorOptions.GitHubPackages);
    protected override JsonTypeInfo<DscGitHubPackageResource> DscTypeInfo => DscJsonContext.Default.DscGitHubPackageResource;
    protected override JsonTypeInfo<GitHubPackageConfig> ItemTypeInfo => DscJsonContext.Default.GitHubPackageConfig;
    protected override IReadOnlySet<string> IdentityKeyProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PackageIdentifier" };

    protected override List<GitHubPackageConfig> GetList(RedirectorOptions options) => options.GitHubPackages;
    protected override bool? GetDesiredExist(DscGitHubPackageResource input) => input.Exist;

    protected override void ValidateKey(DscGitHubPackageResource input)
    {
        if (string.IsNullOrWhiteSpace(input.PackageIdentifier))
        {
            throw new DscResourceInputException("Property 'PackageIdentifier' is required.");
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

internal sealed class GitHubSourceDscHandler(string defaultConfigPath) : ListItemDscHandler<DscGitHubSourceResource, GitHubSourceConfig>(defaultConfigPath)
{
    private static readonly IReadOnlyList<string> ResourceTags = ["WinGet", "GitHub", "WinGetLocalRedirector"];

    public override string CommandName => "github-source";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/GitHubSource";
    public override string Description => "Manages a GitHub Releases auto-discovery source in WinGet Local Redirector appsettings.json.";
    public override IReadOnlyList<string> Tags => ResourceTags;
    protected override string ArrayPropertyName => nameof(RedirectorOptions.GitHubSources);
    protected override JsonTypeInfo<DscGitHubSourceResource> DscTypeInfo => DscJsonContext.Default.DscGitHubSourceResource;
    protected override JsonTypeInfo<GitHubSourceConfig> ItemTypeInfo => DscJsonContext.Default.GitHubSourceConfig;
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

    protected override List<GitHubSourceConfig> GetList(RedirectorOptions options) => options.GitHubSources;
    protected override bool? GetDesiredExist(DscGitHubSourceResource input) => input.Exist;

    protected override void ValidateKey(DscGitHubSourceResource input)
    {
        if (!RedirectorOptionsValidator.IsValidGitHubRepository(input.Repository))
        {
            throw new DscResourceInputException("Property 'Repository' is required in 'owner/repo' format.");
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

internal sealed class NuGetPackageDscHandler(string defaultConfigPath) : ListItemDscHandler<DscNuGetPackageResource, NuGetPackageConfig>(defaultConfigPath)
{
    private static readonly IReadOnlyList<string> ResourceTags = ["WinGet", "NuGet", "WinGetLocalRedirector"];

    public override string CommandName => "nuget-package";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/NuGetPackage";
    public override string Description => "Manages a generic NuGet v3 package mapping in WinGet Local Redirector appsettings.json.";
    public override IReadOnlyList<string> Tags => ResourceTags;
    protected override string ArrayPropertyName => nameof(RedirectorOptions.NuGetPackages);
    protected override JsonTypeInfo<DscNuGetPackageResource> DscTypeInfo => DscJsonContext.Default.DscNuGetPackageResource;
    protected override JsonTypeInfo<NuGetPackageConfig> ItemTypeInfo => DscJsonContext.Default.NuGetPackageConfig;
    protected override IReadOnlySet<string> IdentityKeyProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PackageIdentifier" };

    protected override List<NuGetPackageConfig> GetList(RedirectorOptions options) => options.NuGetPackages;
    protected override bool? GetDesiredExist(DscNuGetPackageResource input) => input.Exist;

    protected override void ValidateKey(DscNuGetPackageResource input)
    {
        if (string.IsNullOrWhiteSpace(input.PackageIdentifier))
        {
            throw new DscResourceInputException("Property 'PackageIdentifier' is required.");
        }
    }

    protected override bool MatchesKey(NuGetPackageConfig item, DscNuGetPackageResource input)
        => string.Equals(item.PackageIdentifier.Trim(), input.PackageIdentifier.Trim(), StringComparison.OrdinalIgnoreCase);

    protected override JsonObject BuildAbsentState(DscNuGetPackageResource input, string? configPath)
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

internal sealed class NuGetSourceDscHandler(string defaultConfigPath) : ListItemDscHandler<DscNuGetSourceResource, NuGetSourceConfig>(defaultConfigPath)
{
    private static readonly IReadOnlyList<string> ResourceTags = ["WinGet", "NuGet", "WinGetLocalRedirector"];

    public override string CommandName => "nuget-source";
    public override string ResourceType => "Shmuelie.WinGetLocalRedirector/NuGetSource";
    public override string Description => "Manages a generic NuGet v3 auto-discovery source in WinGet Local Redirector appsettings.json.";
    public override IReadOnlyList<string> Tags => ResourceTags;
    protected override string ArrayPropertyName => nameof(RedirectorOptions.NuGetSources);
    protected override JsonTypeInfo<DscNuGetSourceResource> DscTypeInfo => DscJsonContext.Default.DscNuGetSourceResource;
    protected override JsonTypeInfo<NuGetSourceConfig> ItemTypeInfo => DscJsonContext.Default.NuGetSourceConfig;
    protected override IReadOnlySet<string> IdentityKeyProperties { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ServiceIndexUrl",
        "PackageNameQuery",
        "PackageNamePattern",
        "VersionPattern",
        "ExcludeVersionPattern",
        "VersionFilterRegex",
    };

    protected override List<NuGetSourceConfig> GetList(RedirectorOptions options) => options.NuGetSources;
    protected override bool? GetDesiredExist(DscNuGetSourceResource input) => input.Exist;

    protected override void ValidateKey(DscNuGetSourceResource input)
    {
        if (string.IsNullOrWhiteSpace(input.ServiceIndexUrl))
        {
            throw new DscResourceInputException("Property 'ServiceIndexUrl' is required.");
        }
    }

    protected override bool MatchesKey(NuGetSourceConfig item, DscNuGetSourceResource input)
        => DscJsonHelpers.EqualsOrgIgnoreCase(item.ServiceIndexUrl, input.ServiceIndexUrl)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.PackageNameQuery, input.PackageNameQuery)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.PackageNamePattern, input.PackageNamePattern)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.VersionPattern, input.VersionPattern)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.ExcludeVersionPattern, input.ExcludeVersionPattern)
            && DscJsonHelpers.EqualsOptionalIgnoreCase(item.VersionFilterRegex, input.VersionFilterRegex);

    protected override JsonObject BuildAbsentState(DscNuGetSourceResource input, string? configPath)
    {
        var obj = new JsonObject();
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            obj["ConfigPath"] = configPath;
        }

        obj["_exist"] = false;
        obj["ServiceIndexUrl"] = input.ServiceIndexUrl;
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
