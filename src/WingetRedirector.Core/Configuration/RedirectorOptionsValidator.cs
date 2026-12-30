using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace WingetRedirector.Core.Configuration;

internal sealed class RedirectorOptionsValidator : IValidateOptions<RedirectorOptions>
{
    public ValidateOptionsResult Validate(string? name, RedirectorOptions options)
    {
        List<string> failures = [];

        if (string.IsNullOrWhiteSpace(options.SourceIdentifier) || options.SourceIdentifier.Length < 3)
        {
            failures.Add("Redirector:SourceIdentifier must be at least 3 characters.");
        }

        if (options.Port is < 1 or > 65535)
        {
            failures.Add($"Redirector:Port ({options.Port}) must be between 1 and 65535.");
        }

        if (!IsValidHttpsUri(options.DefaultOrganization))
        {
            failures.Add($"Redirector:DefaultOrganization ('{options.DefaultOrganization}') must be a valid HTTPS URI.");
        }

        if (options.BuildsPerPackage < 1)
        {
            failures.Add("Redirector:BuildsPerPackage must be at least 1.");
        }

        if (options.MetadataCacheTtlSeconds < 0)
        {
            failures.Add("Redirector:MetadataCacheTtlSeconds cannot be negative.");
        }

        if (options.MaxInspectedCacheEntries < 1)
        {
            failures.Add("Redirector:MaxInspectedCacheEntries must be at least 1.");
        }

        if (options.HttpsCertificate is not null)
        {
            ValidateHttpsCertificate(options.HttpsCertificate, failures);
        }

        for (int i = 0; i < options.Packages.Count; i++)
        {
            PackageMappingConfig pkg = options.Packages[i];
            string prefix = $"Redirector:Packages[{i}]";

            if (string.IsNullOrWhiteSpace(pkg.PackageIdentifier))
            {
                failures.Add($"{prefix}:PackageIdentifier is required.");
            }

            if (string.IsNullOrWhiteSpace(pkg.Project))
            {
                failures.Add($"{prefix}:Project is required.");
            }

            if (pkg.DefinitionId <= 0)
            {
                failures.Add($"{prefix}:DefinitionId must be greater than 0.");
            }

            if (!string.IsNullOrWhiteSpace(pkg.Organization) && !IsValidHttpsUri(pkg.Organization))
            {
                failures.Add($"{prefix}:Organization ('{pkg.Organization}') must be a valid HTTPS URI.");
            }

            if (options.RequireBranchFilter && string.IsNullOrWhiteSpace(pkg.Branch))
            {
                failures.Add($"{prefix}:Branch is required when Redirector:RequireBranchFilter is true.");
            }

            if (HasBlankEntries(pkg.BuildTags))
            {
                failures.Add($"{prefix}:BuildTags cannot contain blank or whitespace entries.");
            }

            if (HasBlankEntries(pkg.RequiredStages))
            {
                failures.Add($"{prefix}:RequiredStages cannot contain blank or whitespace entries.");
            }

            if (!string.IsNullOrWhiteSpace(pkg.BuildNumberRegex) && !IsValidRegex(pkg.BuildNumberRegex))
            {
                failures.Add($"{prefix}:BuildNumberRegex ('{pkg.BuildNumberRegex}') is not a valid regular expression.");
            }

            if (pkg.VersionSource == VersionSourceMode.BuildNumberRegex)
            {
                if (string.IsNullOrWhiteSpace(pkg.VersionRegex))
                {
                    failures.Add($"{prefix}:VersionRegex is required when VersionSource is BuildNumberRegex.");
                }
                else if (!IsValidRegex(pkg.VersionRegex))
                {
                    failures.Add($"{prefix}:VersionRegex ('{pkg.VersionRegex}') is not a valid regular expression.");
                }
            }

            if (pkg.Installers.Count == 0 && string.IsNullOrWhiteSpace(pkg.YamlManifestPath) && string.IsNullOrWhiteSpace(pkg.ArtifactYamlPath))
            {
                failures.Add($"{prefix} must define at least one Installer or a YamlManifestPath/ArtifactYamlPath.");
            }

            for (int j = 0; j < pkg.Installers.Count; j++)
            {
                InstallerMappingConfig inst = pkg.Installers[j];
                string instPrefix = $"{prefix}:Installers[{j}]";
                if (string.IsNullOrWhiteSpace(inst.ArtifactName))
                {
                    failures.Add($"{instPrefix}:ArtifactName is required.");
                }

                if (string.IsNullOrWhiteSpace(inst.FilePath)
                    && string.IsNullOrWhiteSpace(inst.FilePattern)
                    && string.IsNullOrWhiteSpace(inst.FolderPath))
                {
                    failures.Add($"{instPrefix} must specify FilePath, FilePattern, or FolderPath.");
                }
            }
        }

        for (int i = 0; i < options.PipelineSources.Count; i++)
        {
            PipelineSourceConfig src = options.PipelineSources[i];
            string prefix = $"Redirector:PipelineSources[{i}]";

            if (string.IsNullOrWhiteSpace(src.Project))
            {
                failures.Add($"{prefix}:Project is required.");
            }

            if (src.DefinitionId <= 0)
            {
                failures.Add($"{prefix}:DefinitionId must be greater than 0.");
            }

            if (string.IsNullOrWhiteSpace(src.ManifestArtifactName))
            {
                failures.Add($"{prefix}:ManifestArtifactName is required.");
            }

            if (!string.IsNullOrWhiteSpace(src.Organization) && !IsValidHttpsUri(src.Organization))
            {
                failures.Add($"{prefix}:Organization ('{src.Organization}') must be a valid HTTPS URI.");
            }

            if (options.RequireBranchFilter && string.IsNullOrWhiteSpace(src.Branch))
            {
                failures.Add($"{prefix}:Branch is required when Redirector:RequireBranchFilter is true.");
            }

            if (HasBlankEntries(src.BuildTags))
            {
                failures.Add($"{prefix}:BuildTags cannot contain blank or whitespace entries.");
            }

            if (HasBlankEntries(src.RequiredStages))
            {
                failures.Add($"{prefix}:RequiredStages cannot contain blank or whitespace entries.");
            }

            if (!string.IsNullOrWhiteSpace(src.BuildNumberRegex) && !IsValidRegex(src.BuildNumberRegex))
            {
                failures.Add($"{prefix}:BuildNumberRegex ('{src.BuildNumberRegex}') is not a valid regular expression.");
            }

            if (src.VersionSource == VersionSourceMode.BuildNumberRegex)
            {
                if (string.IsNullOrWhiteSpace(src.VersionRegex))
                {
                    failures.Add($"{prefix}:VersionRegex is required when VersionSource is BuildNumberRegex.");
                }
                else if (!IsValidRegex(src.VersionRegex))
                {
                    failures.Add($"{prefix}:VersionRegex ('{src.VersionRegex}') is not a valid regular expression.");
                }
            }
        }

        for (int i = 0; i < options.FeedPackages.Count; i++)
        {
            FeedPackageConfig pkg = options.FeedPackages[i];
            string prefix = $"Redirector:FeedPackages[{i}]";

            if (string.IsNullOrWhiteSpace(pkg.PackageIdentifier))
            {
                failures.Add($"{prefix}:PackageIdentifier is required.");
            }

            if (string.IsNullOrWhiteSpace(pkg.Feed))
            {
                failures.Add($"{prefix}:Feed is required.");
            }

            if (string.IsNullOrWhiteSpace(pkg.FeedPackageName))
            {
                failures.Add($"{prefix}:FeedPackageName is required.");
            }

            if (!string.IsNullOrWhiteSpace(pkg.Organization) && !IsValidHttpsUri(pkg.Organization))
            {
                failures.Add($"{prefix}:Organization ('{pkg.Organization}') must be a valid HTTPS URI.");
            }

            if (pkg.VersionsCount is <= 0)
            {
                failures.Add($"{prefix}:VersionsCount must be greater than 0 when specified.");
            }

            if (pkg.VersionSource == VersionSourceMode.BuildNumberRegex)
            {
                if (string.IsNullOrWhiteSpace(pkg.VersionRegex))
                {
                    failures.Add($"{prefix}:VersionRegex is required when VersionSource is BuildNumberRegex.");
                }
                else if (!IsValidRegex(pkg.VersionRegex))
                {
                    failures.Add($"{prefix}:VersionRegex ('{pkg.VersionRegex}') is not a valid regular expression.");
                }
            }

            if (!string.IsNullOrWhiteSpace(pkg.VersionFilterRegex) && !IsValidRegex(pkg.VersionFilterRegex))
            {
                failures.Add($"{prefix}:VersionFilterRegex ('{pkg.VersionFilterRegex}') is not a valid regular expression.");
            }
        }

        for (int i = 0; i < options.FeedSources.Count; i++)
        {
            FeedSourceConfig src = options.FeedSources[i];
            string prefix = $"Redirector:FeedSources[{i}]";

            if (string.IsNullOrWhiteSpace(src.Feed))
            {
                failures.Add($"{prefix}:Feed is required.");
            }

            if (!string.IsNullOrWhiteSpace(src.Organization) && !IsValidHttpsUri(src.Organization))
            {
                failures.Add($"{prefix}:Organization ('{src.Organization}') must be a valid HTTPS URI.");
            }

            if (src.MaxPackages < 1)
            {
                failures.Add($"{prefix}:MaxPackages must be at least 1.");
            }

            if (src.VersionsCount is <= 0)
            {
                failures.Add($"{prefix}:VersionsCount must be greater than 0 when specified.");
            }

            if (!string.IsNullOrWhiteSpace(src.VersionFilterRegex) && !IsValidRegex(src.VersionFilterRegex))
            {
                failures.Add($"{prefix}:VersionFilterRegex ('{src.VersionFilterRegex}') is not a valid regular expression.");
            }
        }

        for (int i = 0; i < options.NuGetPackages.Count; i++)
        {
            NuGetPackageConfig pkg = options.NuGetPackages[i];
            string prefix = $"Redirector:NuGetPackages[{i}]";

            if (string.IsNullOrWhiteSpace(pkg.PackageIdentifier))
            {
                failures.Add($"{prefix}:PackageIdentifier is required.");
            }

            if (string.IsNullOrWhiteSpace(pkg.NuGetPackageId))
            {
                failures.Add($"{prefix}:NuGetPackageId is required.");
            }

            if (!IsValidHttpsUri(pkg.ServiceIndexUrl))
            {
                failures.Add($"{prefix}:ServiceIndexUrl ('{pkg.ServiceIndexUrl}') must be a valid HTTPS URI.");
            }

            if (pkg.VersionsCount is <= 0)
            {
                failures.Add($"{prefix}:VersionsCount must be greater than 0 when specified.");
            }

            if (pkg.VersionSource == VersionSourceMode.BuildNumberRegex)
            {
                if (string.IsNullOrWhiteSpace(pkg.VersionRegex))
                {
                    failures.Add($"{prefix}:VersionRegex is required when VersionSource is BuildNumberRegex.");
                }
                else if (!IsValidRegex(pkg.VersionRegex))
                {
                    failures.Add($"{prefix}:VersionRegex ('{pkg.VersionRegex}') is not a valid regular expression.");
                }
            }

            if (!string.IsNullOrWhiteSpace(pkg.VersionFilterRegex) && !IsValidRegex(pkg.VersionFilterRegex))
            {
                failures.Add($"{prefix}:VersionFilterRegex ('{pkg.VersionFilterRegex}') is not a valid regular expression.");
            }
        }

        for (int i = 0; i < options.NuGetSources.Count; i++)
        {
            NuGetSourceConfig src = options.NuGetSources[i];
            string prefix = $"Redirector:NuGetSources[{i}]";

            if (!IsValidHttpsUri(src.ServiceIndexUrl))
            {
                failures.Add($"{prefix}:ServiceIndexUrl ('{src.ServiceIndexUrl}') must be a valid HTTPS URI.");
            }

            if (src.MaxPackages < 1)
            {
                failures.Add($"{prefix}:MaxPackages must be at least 1.");
            }

            if (src.VersionsCount is <= 0)
            {
                failures.Add($"{prefix}:VersionsCount must be greater than 0 when specified.");
            }

            if (!string.IsNullOrWhiteSpace(src.VersionFilterRegex) && !IsValidRegex(src.VersionFilterRegex))
            {
                failures.Add($"{prefix}:VersionFilterRegex ('{src.VersionFilterRegex}') is not a valid regular expression.");
            }
        }

        for (int i = 0; i < options.GitHubPackages.Count; i++)
        {
            GitHubPackageConfig pkg = options.GitHubPackages[i];
            string prefix = $"Redirector:GitHubPackages[{i}]";

            if (string.IsNullOrWhiteSpace(pkg.PackageIdentifier))
            {
                failures.Add($"{prefix}:PackageIdentifier is required.");
            }

            if (!IsValidGitHubRepository(pkg.Repository))
            {
                failures.Add($"{prefix}:Repository ('{pkg.Repository}') must be in 'owner/repo' format.");
            }

            if (!string.IsNullOrWhiteSpace(pkg.ApiBaseUrl) && !IsValidHttpsUri(pkg.ApiBaseUrl))
            {
                failures.Add($"{prefix}:ApiBaseUrl ('{pkg.ApiBaseUrl}') must be a valid HTTPS URI.");
            }

            if (pkg.ReleasesCount is <= 0)
            {
                failures.Add($"{prefix}:ReleasesCount must be greater than 0 when specified.");
            }

            if (pkg.VersionSource == VersionSourceMode.BuildNumberRegex)
            {
                if (string.IsNullOrWhiteSpace(pkg.VersionRegex))
                {
                    failures.Add($"{prefix}:VersionRegex is required when VersionSource is BuildNumberRegex.");
                }
                else if (!IsValidRegex(pkg.VersionRegex))
                {
                    failures.Add($"{prefix}:VersionRegex ('{pkg.VersionRegex}') is not a valid regular expression.");
                }
            }

            if (!string.IsNullOrWhiteSpace(pkg.TagRegex) && !IsValidRegex(pkg.TagRegex))
            {
                failures.Add($"{prefix}:TagRegex ('{pkg.TagRegex}') is not a valid regular expression.");
            }

            if (pkg.Installers.Count == 0
                && string.IsNullOrWhiteSpace(pkg.YamlManifestPath)
                && string.IsNullOrWhiteSpace(pkg.ManifestAssetPattern))
            {
                failures.Add($"{prefix} must define at least one Installer or a YamlManifestPath/ManifestAssetPattern.");
            }

            for (int j = 0; j < pkg.Installers.Count; j++)
            {
                GitHubInstallerMappingConfig inst = pkg.Installers[j];
                string instPrefix = $"{prefix}:Installers[{j}]";
                if (string.IsNullOrWhiteSpace(inst.AssetName) && string.IsNullOrWhiteSpace(inst.AssetPattern))
                {
                    failures.Add($"{instPrefix} must specify AssetName or AssetPattern.");
                }
            }
        }

        for (int i = 0; i < options.GitHubSources.Count; i++)
        {
            GitHubSourceConfig src = options.GitHubSources[i];
            string prefix = $"Redirector:GitHubSources[{i}]";

            if (!IsValidGitHubRepository(src.Repository))
            {
                failures.Add($"{prefix}:Repository ('{src.Repository}') must be in 'owner/repo' format.");
            }

            if (!string.IsNullOrWhiteSpace(src.ApiBaseUrl) && !IsValidHttpsUri(src.ApiBaseUrl))
            {
                failures.Add($"{prefix}:ApiBaseUrl ('{src.ApiBaseUrl}') must be a valid HTTPS URI.");
            }

            if (src.ReleasesCount is <= 0)
            {
                failures.Add($"{prefix}:ReleasesCount must be greater than 0 when specified.");
            }

            if (!string.IsNullOrWhiteSpace(src.TagRegex) && !IsValidRegex(src.TagRegex))
            {
                failures.Add($"{prefix}:TagRegex ('{src.TagRegex}') is not a valid regular expression.");
            }
        }

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }

    internal static bool IsValidGitHubRepository(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        int slash = trimmed.IndexOf('/');
        if (slash <= 0 || slash >= trimmed.Length - 1)
        {
            return false;
        }

        if (trimmed.IndexOf('/', slash + 1) >= 0)
        {
            return false;
        }

        string owner = trimmed[..slash];
        string repo = trimmed[(slash + 1)..];
        return !owner.Any(char.IsWhiteSpace) && !repo.Any(char.IsWhiteSpace);
    }

    private static bool IsValidHttpsUri(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static bool IsValidRegex(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(1));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool HasBlankEntries(IReadOnlyList<string>? values)
        => values is not null && values.Any(string.IsNullOrWhiteSpace);

    private static void ValidateHttpsCertificate(HttpsCertificateConfig cert, List<string> failures)
    {
        if (!cert.HasAnySetting)
        {
            return;
        }

        const string prefix = "Redirector:HttpsCertificate";
        bool hasThumbprint = !string.IsNullOrWhiteSpace(cert.Thumbprint);
        bool hasSubject = !string.IsNullOrWhiteSpace(cert.Subject);
        bool hasStore = !string.IsNullOrWhiteSpace(cert.Store);
        bool hasLocation = !string.IsNullOrWhiteSpace(cert.Location);
        bool hasPath = !string.IsNullOrWhiteSpace(cert.Path);
        bool hasKeyPath = !string.IsNullOrWhiteSpace(cert.KeyPath);
        bool hasPasswordEnv = !string.IsNullOrWhiteSpace(cert.PasswordEnvironmentVariable);

        bool hasStoreOption = hasThumbprint || hasSubject || hasStore || hasLocation;
        bool hasFileOption = hasPath || hasKeyPath || hasPasswordEnv;

        if (!hasThumbprint && !hasSubject && !hasPath)
        {
            failures.Add($"{prefix} must specify one of Thumbprint, Subject, or Path.");
        }

        if (hasStoreOption && hasFileOption)
        {
            failures.Add($"{prefix} cannot combine Windows certificate store options (Thumbprint/Subject/Store/Location) with file options (Path/KeyPath/PasswordEnvironmentVariable).");
        }

        if (hasThumbprint && hasSubject)
        {
            failures.Add($"{prefix} cannot specify both Thumbprint and Subject.");
        }

        if ((hasKeyPath || hasPasswordEnv) && !hasPath)
        {
            failures.Add($"{prefix}:Path is required when KeyPath or PasswordEnvironmentVariable is specified.");
        }

        if (hasLocation
            && !cert.Location!.Trim().Equals("CurrentUser", StringComparison.OrdinalIgnoreCase)
            && !cert.Location!.Trim().Equals("LocalMachine", StringComparison.OrdinalIgnoreCase))
        {
            failures.Add($"{prefix}:Location ('{cert.Location}') must be 'CurrentUser' or 'LocalMachine'.");
        }

        if (hasThumbprint)
        {
            string normalized = HttpsCertificateManager.NormalizeThumbprint(cert.Thumbprint!);
            if ((normalized.Length != 40 && normalized.Length != 64)
                || !normalized.All(Uri.IsHexDigit))
            {
                failures.Add($"{prefix}:Thumbprint ('{cert.Thumbprint}') must be a valid 40-character SHA-1 or 64-character SHA-256 hexadecimal thumbprint.");
            }
        }
    }
}
