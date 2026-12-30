using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Win32;
using WingetRedirector.Core.Dsc;

namespace WingetRedirector.Core.Configuration;

public enum PolicyHive
{
    LocalMachine = 0,
    CurrentUser = 1,
}

public interface IPolicyRegistryReader
{
    IReadOnlyDictionary<string, object>? ReadValues(PolicyHive hive, string subKeyPath);
}

public sealed class WindowsPolicyRegistryReader : IPolicyRegistryReader
{
    public IReadOnlyDictionary<string, object>? ReadValues(PolicyHive hive, string subKeyPath)
    {
        RegistryKey root = hive == PolicyHive.LocalMachine ? Registry.LocalMachine : Registry.CurrentUser;
        using RegistryKey? key = root.OpenSubKey(subKeyPath, writable: false);
        if (key is null)
        {
            return null;
        }

        string[] names = key.GetValueNames();
        if (names.Length == 0)
        {
            return null;
        }

        Dictionary<string, object> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            object? value = key.GetValue(name);
            if (value is not null)
            {
                result[name] = value;
            }
        }

        return result.Count > 0 ? result : null;
    }
}

public sealed class PolicyConfigurationException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

public sealed record EffectivePolicyStatus(
    bool IsPolicyActive,
    bool AllowUserConfig,
    bool AllowUserSources,
    string? EffectivePolicyConfigPath,
    IReadOnlyList<string> ActiveLayers,
    int? EnforcedPort = null)
{
    public static EffectivePolicyStatus None { get; } = new(
        IsPolicyActive: false,
        AllowUserConfig: true,
        AllowUserSources: true,
        EffectivePolicyConfigPath: null,
        ActiveLayers: []);
}

public sealed record EffectiveConfigurationResult(
    RedirectorOptions Options,
    EffectivePolicyStatus PolicyStatus);

internal sealed class PolicyLayerData
{
    public required string LayerName { get; init; }
    public bool? AllowUserConfig { get; set; }
    public bool? AllowUserSources { get; set; }
    public string? PolicyConfigPath { get; set; }

    public string? SourceIdentifier { get; set; }
    public int? Port { get; set; }
    public string? DefaultOrganization { get; set; }
    public string? DefaultTenantId { get; set; }
    public int? BuildsPerPackage { get; set; }
    public int? MetadataCacheTtlSeconds { get; set; }
    public int? MaxInspectedCacheEntries { get; set; }
    public string? CallerHeaderSecret { get; set; }
    public bool HasCallerHeaderSecret { get; set; }
    public bool? RequireBranchFilter { get; set; }
    public string? MetadataCachePath { get; set; }
    public HttpsCertificateConfig? HttpsCertificate { get; set; }
    public bool HasHttpsCertificate { get; set; }

    public List<PackageMappingConfig>? Packages { get; set; }
    public List<PipelineSourceConfig>? PipelineSources { get; set; }
    public List<FeedPackageConfig>? FeedPackages { get; set; }
    public List<FeedSourceConfig>? FeedSources { get; set; }
    public List<NuGetPackageConfig>? NuGetPackages { get; set; }
    public List<NuGetSourceConfig>? NuGetSources { get; set; }
    public List<GitHubPackageConfig>? GitHubPackages { get; set; }
    public List<GitHubSourceConfig>? GitHubSources { get; set; }

    public bool HasAnyValue =>
        AllowUserConfig.HasValue
        || AllowUserSources.HasValue
        || !string.IsNullOrWhiteSpace(PolicyConfigPath)
        || SourceIdentifier is not null
        || Port.HasValue
        || DefaultOrganization is not null
        || DefaultTenantId is not null
        || BuildsPerPackage.HasValue
        || MetadataCacheTtlSeconds.HasValue
        || MaxInspectedCacheEntries.HasValue
        || HasCallerHeaderSecret
        || RequireBranchFilter.HasValue
        || MetadataCachePath is not null
        || HasHttpsCertificate
        || Packages is not null
        || PipelineSources is not null
        || FeedPackages is not null
        || FeedSources is not null
        || NuGetPackages is not null
        || NuGetSources is not null
        || GitHubPackages is not null
        || GitHubSources is not null;
}

public static class PolicyConfigurationResolver
{
    public const string PolicyRegistrySubKey = @"Software\Policies\Shmuelie\WingetLocalRedirector";

    public static string DefaultMachineConfigPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "winget-local-redirector",
        "appsettings.json");

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly RedirectorOptionsValidator Validator = new();

    public static EffectiveConfigurationResult ResolveEffectiveOptions(
        RedirectorOptions? bundledDefaults,
        RedirectorOptions? userFileOptions,
        RedirectorOptions? cliAndEnvOptions,
        string? machineConfigPath = null,
        IPolicyRegistryReader? registryReader = null,
        bool validateResult = true)
    {
        IPolicyRegistryReader reader = registryReader ?? new WindowsPolicyRegistryReader();

        PolicyLayerData? machineReg = ReadRegistryLayer(reader, PolicyHive.LocalMachine, "MachinePolicyRegistry");
        PolicyLayerData? userReg = ReadRegistryLayer(reader, PolicyHive.CurrentUser, "UserPolicyRegistry");

        // Determine PolicyConfigPath (Machine Registry > User Registry > default %ProgramData%).
        string? explicitPolicyPath = machineReg?.PolicyConfigPath ?? userReg?.PolicyConfigPath;
        string effectiveMachineJsonPath = !string.IsNullOrWhiteSpace(explicitPolicyPath)
            ? Environment.ExpandEnvironmentVariables(explicitPolicyPath.Trim())
            : (machineConfigPath ?? DefaultMachineConfigPath);

        PolicyLayerData? machineJson = ReadJsonPolicyFile(
            effectiveMachineJsonPath,
            mustExist: !string.IsNullOrWhiteSpace(explicitPolicyPath),
            layerName: !string.IsNullOrWhiteSpace(explicitPolicyPath) ? "PolicyConfigPathJson" : "ProgramDataJson");

        // Resolve MDM lockdown flags (Machine Registry > User Registry > Machine JSON > default true).
        bool allowUserConfig = machineReg?.AllowUserConfig
            ?? userReg?.AllowUserConfig
            ?? machineJson?.AllowUserConfig
            ?? true;
        bool allowUserSources = machineReg?.AllowUserSources
            ?? userReg?.AllowUserSources
            ?? machineJson?.AllowUserSources
            ?? true;

        List<string> activeLayers = [];
        if (machineReg is { HasAnyValue: true }) activeLayers.Add(machineReg.LayerName);
        if (userReg is { HasAnyValue: true }) activeLayers.Add(userReg.LayerName);
        if (machineJson is { HasAnyValue: true }) activeLayers.Add(machineJson.LayerName);

        // Precedence from lowest (applied first) to highest (applied last):
        // 6. Code defaults / bundled appsettings.json
        // 5. User appsettings.json (%APPDATA%)
        // 4. CLI args & environment variables
        // 3. Machine-managed JSON (%ProgramData% / PolicyConfigPath)
        // 2. User Policy Registry (HKCU)
        // 1. Machine Policy Registry (HKLM)
        var effective = new RedirectorOptions();

        if (bundledDefaults is not null)
        {
            ApplyOptionsScalars(effective, bundledDefaults);
            MergeCollections(effective, bundledDefaults);
        }

        if (userFileOptions is not null)
        {
            if (allowUserConfig)
            {
                ApplyOptionsScalars(effective, userFileOptions);
            }

            if (allowUserSources)
            {
                MergeCollections(effective, userFileOptions);
            }
        }

        if (cliAndEnvOptions is not null)
        {
            if (allowUserConfig)
            {
                ApplyOptionsScalars(effective, cliAndEnvOptions);
            }

            if (allowUserSources)
            {
                MergeCollections(effective, cliAndEnvOptions);
            }
        }

        // Apply policy layers from lowest policy precedence to highest so HKLM always wins.
        if (machineJson is not null) ApplyPolicyLayer(effective, machineJson);
        if (userReg is not null) ApplyPolicyLayer(effective, userReg);
        if (machineReg is not null) ApplyPolicyLayer(effective, machineReg);

        if (validateResult)
        {
            ValidateOptionsResult validation = Validator.Validate(name: null, effective);
            if (validation.Failed)
            {
                string detail = validation.Failures is not null
                    ? string.Join("; ", validation.Failures)
                    : validation.FailureMessage ?? "Invalid effective configuration.";
                throw new PolicyConfigurationException($"Effective Redirector configuration failed validation: {detail}");
            }
        }

        int? enforcedPort = machineReg?.Port ?? userReg?.Port ?? machineJson?.Port;
        var status = new EffectivePolicyStatus(
            IsPolicyActive: activeLayers.Count > 0,
            AllowUserConfig: allowUserConfig,
            AllowUserSources: allowUserSources,
            EffectivePolicyConfigPath: machineJson is { HasAnyValue: true } ? effectiveMachineJsonPath : null,
            ActiveLayers: activeLayers,
            EnforcedPort: enforcedPort);

        return new EffectiveConfigurationResult(effective, status);
    }

    public static EffectiveConfigurationResult ResolveFromFiles(
        string userConfigPath,
        string? bundledConfigPath = null,
        string? machineConfigPath = null,
        IPolicyRegistryReader? registryReader = null,
        bool validateResult = true)
    {
        RedirectorOptions? bundled = !string.IsNullOrWhiteSpace(bundledConfigPath) && File.Exists(bundledConfigPath)
            ? ConfigFileStore.Load(bundledConfigPath).Options
            : null;
        RedirectorOptions? user = File.Exists(userConfigPath)
            ? ConfigFileStore.Load(userConfigPath).Options
            : null;

        return ResolveEffectiveOptions(
            bundledDefaults: bundled,
            userFileOptions: user,
            cliAndEnvOptions: null,
            machineConfigPath: machineConfigPath,
            registryReader: registryReader,
            validateResult: validateResult);
    }

    public static string? ResolvePolicyMachineJsonPath(
        string? defaultMachineConfigPath = null,
        IPolicyRegistryReader? registryReader = null)
    {
        IPolicyRegistryReader reader = registryReader ?? new WindowsPolicyRegistryReader();
        PolicyLayerData? machineReg = ReadRegistryLayer(reader, PolicyHive.LocalMachine, "MachinePolicyRegistry");
        PolicyLayerData? userReg = ReadRegistryLayer(reader, PolicyHive.CurrentUser, "UserPolicyRegistry");
        string? explicitPath = machineReg?.PolicyConfigPath ?? userReg?.PolicyConfigPath;
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Environment.ExpandEnvironmentVariables(explicitPath.Trim());
        }

        return defaultMachineConfigPath ?? DefaultMachineConfigPath;
    }

    internal static PolicyLayerData? ReadRegistryLayer(
        IPolicyRegistryReader reader,
        PolicyHive hive,
        string layerName)
    {
        IReadOnlyDictionary<string, object>? values = reader.ReadValues(hive, PolicyRegistrySubKey);
        if (values is null || values.Count == 0)
        {
            return null;
        }

        var layer = new PolicyLayerData { LayerName = layerName };

        // Apply unified ConfigJson first so explicit scalar / collection registry values in the same hive override it.
        if (TryGetString(values, "ConfigJson", layerName, out string? configJson) && !string.IsNullOrWhiteSpace(configJson))
        {
            PopulateLayerFromJsonText(layer, configJson, $"{layerName}:ConfigJson");
        }

        if (TryGetBool(values, "AllowUserConfig", layerName, out bool allowUserCfg)) layer.AllowUserConfig = allowUserCfg;
        if (TryGetBool(values, "AllowUserSources", layerName, out bool allowUserSrc)) layer.AllowUserSources = allowUserSrc;
        if (TryGetString(values, "PolicyConfigPath", layerName, out string? policyPath)) layer.PolicyConfigPath = policyPath;

        if (TryGetString(values, "SourceIdentifier", layerName, out string? sourceId)) layer.SourceIdentifier = sourceId;
        if (TryGetInt(values, "Port", layerName, out int port)) layer.Port = port;
        if (TryGetString(values, "DefaultOrganization", layerName, out string? defOrg)) layer.DefaultOrganization = defOrg;
        if (TryGetString(values, "DefaultTenantId", layerName, out string? defTenant)) layer.DefaultTenantId = defTenant;
        if (TryGetInt(values, "BuildsPerPackage", layerName, out int builds)) layer.BuildsPerPackage = builds;
        if (TryGetInt(values, "MetadataCacheTtlSeconds", layerName, out int ttl)) layer.MetadataCacheTtlSeconds = ttl;
        if (TryGetInt(values, "MaxInspectedCacheEntries", layerName, out int maxCache)) layer.MaxInspectedCacheEntries = maxCache;
        if (TryGetString(values, "CallerHeaderSecret", layerName, out string? secret))
        {
            layer.CallerHeaderSecret = secret;
            layer.HasCallerHeaderSecret = true;
        }
        if (TryGetBool(values, "RequireBranchFilter", layerName, out bool reqBranch)) layer.RequireBranchFilter = reqBranch;
        if (TryGetString(values, "MetadataCachePath", layerName, out string? cachePath)) layer.MetadataCachePath = cachePath;
        if (TryGetString(values, "HttpsCertificateJson", layerName, out string? certJson))
        {
            layer.HasHttpsCertificate = true;
            layer.HttpsCertificate = string.IsNullOrWhiteSpace(certJson)
                ? null
                : ParseJsonObject(certJson!, DscJsonContext.Default.HttpsCertificateConfig, $"{layerName}:HttpsCertificateJson");
        }

        if (TryGetString(values, "PackagesJson", layerName, out string? pkgsJson))
            layer.Packages = ParseJsonCollection(pkgsJson!, DscJsonContext.Default.ListPackageMappingConfig, $"{layerName}:PackagesJson");
        if (TryGetString(values, "PipelineSourcesJson", layerName, out string? pipeJson))
            layer.PipelineSources = ParseJsonCollection(pipeJson!, DscJsonContext.Default.ListPipelineSourceConfig, $"{layerName}:PipelineSourcesJson");
        if (TryGetString(values, "FeedPackagesJson", layerName, out string? feedPkgsJson))
            layer.FeedPackages = ParseJsonCollection(feedPkgsJson!, DscJsonContext.Default.ListFeedPackageConfig, $"{layerName}:FeedPackagesJson");
        if (TryGetString(values, "FeedSourcesJson", layerName, out string? feedSrcJson))
            layer.FeedSources = ParseJsonCollection(feedSrcJson!, DscJsonContext.Default.ListFeedSourceConfig, $"{layerName}:FeedSourcesJson");
        if (TryGetString(values, "NuGetPackagesJson", layerName, out string? nugetPkgsJson))
            layer.NuGetPackages = ParseJsonCollection(nugetPkgsJson!, DscJsonContext.Default.ListNuGetPackageConfig, $"{layerName}:NuGetPackagesJson");
        if (TryGetString(values, "NuGetSourcesJson", layerName, out string? nugetSrcJson))
            layer.NuGetSources = ParseJsonCollection(nugetSrcJson!, DscJsonContext.Default.ListNuGetSourceConfig, $"{layerName}:NuGetSourcesJson");
        if (TryGetString(values, "GitHubPackagesJson", layerName, out string? ghPkgsJson))
            layer.GitHubPackages = ParseJsonCollection(ghPkgsJson!, DscJsonContext.Default.ListGitHubPackageConfig, $"{layerName}:GitHubPackagesJson");
        if (TryGetString(values, "GitHubSourcesJson", layerName, out string? ghSrcJson))
            layer.GitHubSources = ParseJsonCollection(ghSrcJson!, DscJsonContext.Default.ListGitHubSourceConfig, $"{layerName}:GitHubSourcesJson");

        return layer.HasAnyValue ? layer : null;
    }

    internal static PolicyLayerData? ReadJsonPolicyFile(string path, bool mustExist, string layerName)
    {
        if (!File.Exists(path))
        {
            if (mustExist)
            {
                throw new PolicyConfigurationException(
                    $"Configured policy file '{path}' ({layerName}) does not exist. Refusing to fall back to unrestricted user configuration.");
            }

            return null;
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PolicyConfigurationException(
                $"Failed to read policy configuration file '{path}' ({layerName}): {ex.Message}",
                ex);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var layer = new PolicyLayerData { LayerName = layerName };
        PopulateLayerFromJsonText(layer, text, $"{layerName} ('{path}')");
        return layer.HasAnyValue ? layer : null;
    }

    private static void PopulateLayerFromJsonText(PolicyLayerData layer, string jsonText, string sourceLabel)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(jsonText, documentOptions: ReadOptions);
        }
        catch (JsonException ex)
        {
            throw new PolicyConfigurationException($"Malformed policy JSON in {sourceLabel}: {ex.Message}", ex);
        }

        if (parsed is not JsonObject rootObj)
        {
            throw new PolicyConfigurationException($"Policy JSON in {sourceLabel} must be a JSON object.");
        }

        // Accept either { "Redirector": { ... }, "Policy": { ... } } or a direct Redirector object.
        JsonObject? section = TryGetObjectProperty(rootObj, RedirectorOptions.SectionName);
        JsonObject target = section ?? rootObj;

        JsonObject? policyMeta = TryGetObjectProperty(rootObj, "Policy");
        if (TryGetJsonBool(policyMeta ?? target, "AllowUserConfig", sourceLabel, out bool auc)) layer.AllowUserConfig = auc;
        if (TryGetJsonBool(policyMeta ?? target, "AllowUserSources", sourceLabel, out bool aus)) layer.AllowUserSources = aus;

        if (TryGetJsonString(target, "SourceIdentifier", sourceLabel, out string? sid)) layer.SourceIdentifier = sid;
        if (TryGetJsonInt(target, "Port", sourceLabel, out int port)) layer.Port = port;
        if (TryGetJsonString(target, "DefaultOrganization", sourceLabel, out string? org)) layer.DefaultOrganization = org;
        if (TryGetJsonString(target, "DefaultTenantId", sourceLabel, out string? tid)) layer.DefaultTenantId = tid;
        if (TryGetJsonInt(target, "BuildsPerPackage", sourceLabel, out int bpp)) layer.BuildsPerPackage = bpp;
        if (TryGetJsonInt(target, "MetadataCacheTtlSeconds", sourceLabel, out int ttl)) layer.MetadataCacheTtlSeconds = ttl;
        if (TryGetJsonInt(target, "MaxInspectedCacheEntries", sourceLabel, out int maxC)) layer.MaxInspectedCacheEntries = maxC;
        if (TryFindProperty(target, "CallerHeaderSecret", out JsonNode? secretNode))
        {
            layer.HasCallerHeaderSecret = true;
            layer.CallerHeaderSecret = secretNode is null ? null : ExpectJsonString(secretNode, "CallerHeaderSecret", sourceLabel);
        }
        if (TryGetJsonBool(target, "RequireBranchFilter", sourceLabel, out bool rbf)) layer.RequireBranchFilter = rbf;
        if (TryGetJsonString(target, "MetadataCachePath", sourceLabel, out string? mcp)) layer.MetadataCachePath = mcp;
        if (TryFindProperty(target, "HttpsCertificate", out JsonNode? certNode))
        {
            layer.HasHttpsCertificate = true;
            layer.HttpsCertificate = certNode is null
                ? null
                : ParseJsonNodeObject(certNode, DscJsonContext.Default.HttpsCertificateConfig, $"{sourceLabel}:HttpsCertificate");
        }

        if (TryFindProperty(target, "Packages", out JsonNode? pkgsNode) && pkgsNode is not null)
            layer.Packages = ParseJsonNodeCollection(pkgsNode, DscJsonContext.Default.ListPackageMappingConfig, $"{sourceLabel}:Packages");
        if (TryFindProperty(target, "PipelineSources", out JsonNode? pipeNode) && pipeNode is not null)
            layer.PipelineSources = ParseJsonNodeCollection(pipeNode, DscJsonContext.Default.ListPipelineSourceConfig, $"{sourceLabel}:PipelineSources");
        if (TryFindProperty(target, "FeedPackages", out JsonNode? fpNode) && fpNode is not null)
            layer.FeedPackages = ParseJsonNodeCollection(fpNode, DscJsonContext.Default.ListFeedPackageConfig, $"{sourceLabel}:FeedPackages");
        if (TryFindProperty(target, "FeedSources", out JsonNode? fsNode) && fsNode is not null)
            layer.FeedSources = ParseJsonNodeCollection(fsNode, DscJsonContext.Default.ListFeedSourceConfig, $"{sourceLabel}:FeedSources");
        if (TryFindProperty(target, "NuGetPackages", out JsonNode? npNode) && npNode is not null)
            layer.NuGetPackages = ParseJsonNodeCollection(npNode, DscJsonContext.Default.ListNuGetPackageConfig, $"{sourceLabel}:NuGetPackages");
        if (TryFindProperty(target, "NuGetSources", out JsonNode? nsNode) && nsNode is not null)
            layer.NuGetSources = ParseJsonNodeCollection(nsNode, DscJsonContext.Default.ListNuGetSourceConfig, $"{sourceLabel}:NuGetSources");
        if (TryFindProperty(target, "GitHubPackages", out JsonNode? gpNode) && gpNode is not null)
            layer.GitHubPackages = ParseJsonNodeCollection(gpNode, DscJsonContext.Default.ListGitHubPackageConfig, $"{sourceLabel}:GitHubPackages");
        if (TryFindProperty(target, "GitHubSources", out JsonNode? gsNode) && gsNode is not null)
            layer.GitHubSources = ParseJsonNodeCollection(gsNode, DscJsonContext.Default.ListGitHubSourceConfig, $"{sourceLabel}:GitHubSources");
    }

    private static void ApplyPolicyLayer(RedirectorOptions target, PolicyLayerData layer)
    {
        if (layer.SourceIdentifier is not null) target.SourceIdentifier = layer.SourceIdentifier;
        if (layer.Port.HasValue) target.Port = layer.Port.Value;
        if (layer.DefaultOrganization is not null) target.DefaultOrganization = layer.DefaultOrganization;
        if (layer.DefaultTenantId is not null) target.DefaultTenantId = layer.DefaultTenantId;
        if (layer.BuildsPerPackage.HasValue) target.BuildsPerPackage = layer.BuildsPerPackage.Value;
        if (layer.MetadataCacheTtlSeconds.HasValue) target.MetadataCacheTtlSeconds = layer.MetadataCacheTtlSeconds.Value;
        if (layer.MaxInspectedCacheEntries.HasValue) target.MaxInspectedCacheEntries = layer.MaxInspectedCacheEntries.Value;
        if (layer.HasCallerHeaderSecret) target.CallerHeaderSecret = layer.CallerHeaderSecret;
        if (layer.RequireBranchFilter.HasValue) target.RequireBranchFilter = layer.RequireBranchFilter.Value;
        if (layer.MetadataCachePath is not null) target.MetadataCachePath = Environment.ExpandEnvironmentVariables(layer.MetadataCachePath);
        if (layer.HasHttpsCertificate) target.HttpsCertificate = layer.HttpsCertificate?.Clone();

        if (layer.Packages is not null) MergeByKey(target.Packages, layer.Packages, p => p.PackageIdentifier.Trim());
        if (layer.PipelineSources is not null) MergeByKey(target.PipelineSources, layer.PipelineSources, BuildPipelineSourceKey);
        if (layer.FeedPackages is not null) MergeByKey(target.FeedPackages, layer.FeedPackages, p => p.PackageIdentifier.Trim());
        if (layer.FeedSources is not null) MergeByKey(target.FeedSources, layer.FeedSources, BuildFeedSourceKey);
        if (layer.NuGetPackages is not null) MergeByKey(target.NuGetPackages, layer.NuGetPackages, p => p.PackageIdentifier.Trim());
        if (layer.NuGetSources is not null) MergeByKey(target.NuGetSources, layer.NuGetSources, BuildNuGetSourceKey);
        if (layer.GitHubPackages is not null) MergeByKey(target.GitHubPackages, layer.GitHubPackages, p => p.PackageIdentifier.Trim());
        if (layer.GitHubSources is not null) MergeByKey(target.GitHubSources, layer.GitHubSources, BuildGitHubSourceKey);
    }

    private static void ApplyOptionsScalars(RedirectorOptions target, RedirectorOptions source)
    {
        var defaults = new RedirectorOptions();
        if (!string.Equals(source.SourceIdentifier, defaults.SourceIdentifier, StringComparison.Ordinal))
            target.SourceIdentifier = source.SourceIdentifier;
        if (source.Port != defaults.Port)
            target.Port = source.Port;
        if (!string.Equals(source.DefaultOrganization, defaults.DefaultOrganization, StringComparison.Ordinal))
            target.DefaultOrganization = source.DefaultOrganization;
        if (!string.Equals(source.DefaultTenantId, defaults.DefaultTenantId, StringComparison.Ordinal))
            target.DefaultTenantId = source.DefaultTenantId;
        if (source.BuildsPerPackage != defaults.BuildsPerPackage)
            target.BuildsPerPackage = source.BuildsPerPackage;
        if (source.MetadataCacheTtlSeconds != defaults.MetadataCacheTtlSeconds)
            target.MetadataCacheTtlSeconds = source.MetadataCacheTtlSeconds;
        if (source.MaxInspectedCacheEntries != defaults.MaxInspectedCacheEntries)
            target.MaxInspectedCacheEntries = source.MaxInspectedCacheEntries;
        if (source.CallerHeaderSecret is not null)
            target.CallerHeaderSecret = source.CallerHeaderSecret;
        if (source.RequireBranchFilter != defaults.RequireBranchFilter)
            target.RequireBranchFilter = source.RequireBranchFilter;
        if (!string.Equals(source.MetadataCachePath, defaults.MetadataCachePath, StringComparison.Ordinal))
            target.MetadataCachePath = source.MetadataCachePath;
        if (source.HttpsCertificate is { HasAnySetting: true })
            target.HttpsCertificate = source.HttpsCertificate.Clone();
    }

    private static void MergeCollections(RedirectorOptions target, RedirectorOptions incoming)
    {
        MergeByKey(target.Packages, incoming.Packages, p => p.PackageIdentifier.Trim());
        MergeByKey(target.PipelineSources, incoming.PipelineSources, BuildPipelineSourceKey);
        MergeByKey(target.FeedPackages, incoming.FeedPackages, p => p.PackageIdentifier.Trim());
        MergeByKey(target.FeedSources, incoming.FeedSources, BuildFeedSourceKey);
        MergeByKey(target.NuGetPackages, incoming.NuGetPackages, p => p.PackageIdentifier.Trim());
        MergeByKey(target.NuGetSources, incoming.NuGetSources, BuildNuGetSourceKey);
        MergeByKey(target.GitHubPackages, incoming.GitHubPackages, p => p.PackageIdentifier.Trim());
        MergeByKey(target.GitHubSources, incoming.GitHubSources, BuildGitHubSourceKey);
    }

    private static void MergeByKey<T>(List<T> target, IEnumerable<T> incoming, Func<T, string> keySelector)
    {
        foreach (T item in incoming)
        {
            string key = keySelector(item);
            int idx = target.FindIndex(existing => string.Equals(keySelector(existing), key, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                target[idx] = item;
            }
            else
            {
                target.Add(item);
            }
        }
    }

    private static string BuildPipelineSourceKey(PipelineSourceConfig s)
        => string.Join('|',
            (s.Organization ?? string.Empty).Trim().TrimEnd('/'),
            s.Project.Trim(),
            s.DefinitionId.ToString(),
            s.ManifestArtifactName.Trim(),
            DscJsonHelpers.NormalizeManifestRootPath(s.ManifestRootPath),
            (s.Branch ?? string.Empty).Trim());

    private static string BuildFeedSourceKey(FeedSourceConfig s)
        => string.Join('|',
            (s.Organization ?? string.Empty).Trim().TrimEnd('/'),
            (s.Project ?? string.Empty).Trim(),
            s.Feed.Trim(),
            s.Protocol.ToString(),
            (s.PackageNameQuery ?? string.Empty).Trim(),
            (s.PackageNamePattern ?? string.Empty).Trim(),
            (s.VersionPattern ?? string.Empty).Trim(),
            (s.ExcludeVersionPattern ?? string.Empty).Trim(),
            (s.VersionFilterRegex ?? string.Empty).Trim());

    private static string BuildNuGetSourceKey(NuGetSourceConfig s)
        => string.Join('|',
            s.ServiceIndexUrl.Trim().TrimEnd('/'),
            (s.PackageNameQuery ?? string.Empty).Trim(),
            (s.PackageNamePattern ?? string.Empty).Trim(),
            (s.VersionPattern ?? string.Empty).Trim(),
            (s.ExcludeVersionPattern ?? string.Empty).Trim(),
            (s.VersionFilterRegex ?? string.Empty).Trim());

    private static string BuildGitHubSourceKey(GitHubSourceConfig s)
        => string.Join('|',
            s.Repository.Trim(),
            (s.ApiBaseUrl ?? string.Empty).Trim().TrimEnd('/'),
            (s.TagPattern ?? string.Empty).Trim(),
            (s.ExcludeTagPattern ?? string.Empty).Trim(),
            (s.TagRegex ?? string.Empty).Trim(),
            (s.ReleaseNamePattern ?? string.Empty).Trim(),
            (s.TargetBranch ?? string.Empty).Trim());

    private static T ParseJsonObject<T>(string json, JsonTypeInfo<T> typeInfo, string label)
    {
        try
        {
            return JsonSerializer.Deserialize(json, typeInfo)
                ?? throw new PolicyConfigurationException($"Policy object '{label}' deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new PolicyConfigurationException($"Malformed JSON object in policy '{label}': {ex.Message}", ex);
        }
    }

    private static T ParseJsonNodeObject<T>(JsonNode node, JsonTypeInfo<T> typeInfo, string label)
    {
        if (node is not JsonObject)
        {
            throw new PolicyConfigurationException($"Policy property '{label}' must be a JSON object.");
        }

        try
        {
            return node.Deserialize(typeInfo)
                ?? throw new PolicyConfigurationException($"Policy object '{label}' deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new PolicyConfigurationException($"Invalid JSON object in policy '{label}': {ex.Message}", ex);
        }
    }

    private static List<T> ParseJsonCollection<T>(string json, JsonTypeInfo<List<T>> typeInfo, string label)
    {
        try
        {
            return JsonSerializer.Deserialize(json, typeInfo)
                ?? throw new PolicyConfigurationException($"Policy collection '{label}' deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new PolicyConfigurationException($"Malformed JSON array in policy '{label}': {ex.Message}", ex);
        }
    }

    private static List<T> ParseJsonNodeCollection<T>(JsonNode node, JsonTypeInfo<List<T>> typeInfo, string label)
    {
        try
        {
            return JsonSerializer.Deserialize(node, typeInfo)
                ?? throw new PolicyConfigurationException($"Policy collection '{label}' deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new PolicyConfigurationException($"Malformed JSON array in policy '{label}': {ex.Message}", ex);
        }
    }

    private static bool TryGetString(IReadOnlyDictionary<string, object> values, string name, string layerName, out string? result)
    {
        result = null;
        if (!values.TryGetValue(name, out object? raw))
        {
            return false;
        }

        if (raw is string s)
        {
            result = s;
            return true;
        }

        throw new PolicyConfigurationException($"Policy value '{layerName}:{name}' must be a string (REG_SZ).");
    }

    private static bool TryGetInt(IReadOnlyDictionary<string, object> values, string name, string layerName, out int result)
    {
        result = 0;
        if (!values.TryGetValue(name, out object? raw))
        {
            return false;
        }

        if (raw is int i)
        {
            result = i;
            return true;
        }

        if (raw is string s && int.TryParse(s.Trim(), out int parsed))
        {
            result = parsed;
            return true;
        }

        throw new PolicyConfigurationException($"Policy value '{layerName}:{name}' must be an integer (REG_DWORD).");
    }

    private static bool TryGetBool(IReadOnlyDictionary<string, object> values, string name, string layerName, out bool result)
    {
        result = false;
        if (!values.TryGetValue(name, out object? raw))
        {
            return false;
        }

        if (raw is int i)
        {
            if (i is 0 or 1)
            {
                result = i == 1;
                return true;
            }

            throw new PolicyConfigurationException($"Policy value '{layerName}:{name}' must be 0 or 1 (REG_DWORD).");
        }

        if (raw is bool b)
        {
            result = b;
            return true;
        }

        if (raw is string s)
        {
            if (bool.TryParse(s.Trim(), out bool parsed))
            {
                result = parsed;
                return true;
            }

            if (s.Trim() is "0" or "1")
            {
                result = s.Trim() == "1";
                return true;
            }
        }

        throw new PolicyConfigurationException($"Policy value '{layerName}:{name}' must be a boolean or 0/1 REG_DWORD.");
    }

    private static JsonObject? TryGetObjectProperty(JsonObject obj, string name)
        => TryFindProperty(obj, name, out JsonNode? node) ? node as JsonObject : null;

    private static bool TryFindProperty(JsonObject obj, string name, out JsonNode? value)
    {
        foreach (KeyValuePair<string, JsonNode?> kvp in obj)
        {
            if (kvp.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = kvp.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static bool TryGetJsonString(JsonObject obj, string name, string sourceLabel, out string? result)
    {
        result = null;
        if (!TryFindProperty(obj, name, out JsonNode? node) || node is null)
        {
            return false;
        }

        result = ExpectJsonString(node, name, sourceLabel);
        return true;
    }

    private static string ExpectJsonString(JsonNode node, string name, string sourceLabel)
    {
        if (node is JsonValue v && v.TryGetValue(out string? s))
        {
            return s;
        }

        throw new PolicyConfigurationException($"Policy property '{name}' in {sourceLabel} must be a JSON string.");
    }

    private static bool TryGetJsonInt(JsonObject obj, string name, string sourceLabel, out int result)
    {
        result = 0;
        if (!TryFindProperty(obj, name, out JsonNode? node) || node is null)
        {
            return false;
        }

        if (node is JsonValue v && v.TryGetValue(out int i))
        {
            result = i;
            return true;
        }

        throw new PolicyConfigurationException($"Policy property '{name}' in {sourceLabel} must be a JSON integer.");
    }

    private static bool TryGetJsonBool(JsonObject obj, string name, string sourceLabel, out bool result)
    {
        result = false;
        if (!TryFindProperty(obj, name, out JsonNode? node) || node is null)
        {
            return false;
        }

        if (node is JsonValue v && v.TryGetValue(out bool b))
        {
            result = b;
            return true;
        }

        throw new PolicyConfigurationException($"Policy property '{name}' in {sourceLabel} must be a JSON boolean.");
    }
}

public sealed class PolicyEnforcementPostConfigureOptions(
    string? bundledConfigPath,
    string userConfigPath,
    string? machineConfigPath,
    IPolicyRegistryReader? registryReader = null) : IPostConfigureOptions<RedirectorOptions>
{
    public EffectivePolicyStatus LatestPolicyStatus { get; private set; } = EffectivePolicyStatus.None;

    public void PostConfigure(string? name, RedirectorOptions options)
    {
        RedirectorOptions? bundled = !string.IsNullOrWhiteSpace(bundledConfigPath) && File.Exists(bundledConfigPath)
            ? ConfigFileStore.Load(bundledConfigPath).Options
            : null;
        RedirectorOptions? user = File.Exists(userConfigPath)
            ? ConfigFileStore.Load(userConfigPath).Options
            : null;

        // 'options' already holds the ASP.NET Core merged result of bundled + user + env + CLI.
        EffectiveConfigurationResult resolved = PolicyConfigurationResolver.ResolveEffectiveOptions(
            bundledDefaults: bundled,
            userFileOptions: user,
            cliAndEnvOptions: options,
            machineConfigPath: machineConfigPath,
            registryReader: registryReader,
            validateResult: false);

        LatestPolicyStatus = resolved.PolicyStatus;
        CopyInto(options, resolved.Options);
    }

    private static void CopyInto(RedirectorOptions target, RedirectorOptions source)
    {
        target.SourceIdentifier = source.SourceIdentifier;
        target.Port = source.Port;
        target.DefaultOrganization = source.DefaultOrganization;
        target.DefaultTenantId = source.DefaultTenantId;
        target.BuildsPerPackage = source.BuildsPerPackage;
        target.MetadataCacheTtlSeconds = source.MetadataCacheTtlSeconds;
        target.MaxInspectedCacheEntries = source.MaxInspectedCacheEntries;
        target.CallerHeaderSecret = source.CallerHeaderSecret;
        target.RequireBranchFilter = source.RequireBranchFilter;
        target.MetadataCachePath = source.MetadataCachePath;
        target.HttpsCertificate = source.HttpsCertificate?.Clone();

        target.Packages = source.Packages;
        target.PipelineSources = source.PipelineSources;
        target.FeedPackages = source.FeedPackages;
        target.FeedSources = source.FeedSources;
        target.NuGetPackages = source.NuGetPackages;
        target.NuGetSources = source.NuGetSources;
        target.GitHubPackages = source.GitHubPackages;
        target.GitHubSources = source.GitHubSources;
    }
}
