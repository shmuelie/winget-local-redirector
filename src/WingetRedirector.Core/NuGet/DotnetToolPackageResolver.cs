using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Inspection;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Core.NuGet;

internal sealed record DotnetToolResolvedTarget(
    string SourcePackageId,
    string Architecture,
    string TargetFramework,
    string RuntimeIdentifier,
    string FolderPrefix,
    string CommandName,
    string CommandExeFileName,
    string EntryPoint,
    bool NeedsAppHost,
    string TargetKey,
    IReadOnlyList<FeedArchiveFileEntry> PayloadFiles,
    IReadOnlyList<PackageDependencyDto> RuntimeDependencies);

internal sealed record DotnetToolPackageAnalysis(
    bool IsDotnetTool,
    bool IsStandaloneRidPackage,
    IReadOnlyList<DotnetToolResolvedTarget> Targets,
    IReadOnlyList<string> CommandNames);

internal sealed class DotnetToolPackageResolver
{
    public static async Task<DotnetToolPackageAnalysis> AnalyzeAsync(
        string scopeKey,
        string packageId,
        string version,
        string? preferredTfm,
        FeedPackageMetadata? metadata,
        Func<string, string, CancellationToken, Task<IReadOnlyList<FeedArchiveFileEntry>>> listFilesAsync,
        Func<string, string, string, CancellationToken, Task<string?>> readTextEntryAsync,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        bool isRidSubPackage = DotnetToolInspector.IsDotnetToolRidPackage(metadata?.PackageTypes);
        bool declaredDotnetTool = DotnetToolInspector.HasPackageType(metadata?.PackageTypes, DotnetToolInspector.DotnetToolPackageType);

        if (isRidSubPackage && !declaredDotnetTool)
        {
            return new DotnetToolPackageAnalysis(
                IsDotnetTool: false,
                IsStandaloneRidPackage: true,
                Targets: [],
                CommandNames: []);
        }

        IReadOnlyList<FeedArchiveFileEntry> files = await listFilesAsync(packageId, version, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<DotnetToolTfmRidEntry> settingsEntries = DotnetToolInspector.FindToolSettingsEntries(files);

        if (settingsEntries.Count == 0)
        {
            return new DotnetToolPackageAnalysis(
                IsDotnetTool: false,
                IsStandaloneRidPackage: false,
                Targets: [],
                CommandNames: []);
        }

        // Check if this is a .NET 10+ Version="2" RID pointer package (tools/any/any/DotnetToolSettings.xml).
        DotnetToolTfmRidEntry? pointerEntry = settingsEntries.FirstOrDefault(e =>
            e.TargetFramework.Equals("any", StringComparison.OrdinalIgnoreCase)
            && e.RuntimeIdentifier.Equals("any", StringComparison.OrdinalIgnoreCase));

        if (pointerEntry is not null)
        {
            string? pointerXml = await readTextEntryAsync(packageId, version, pointerEntry.SettingsPath, cancellationToken).ConfigureAwait(false);
            ParsedDotnetToolSettings? pointerSettings = pointerXml is not null
                ? DotnetToolInspector.ParseDotnetToolSettings(pointerXml)
                : null;

            if (pointerSettings is { FormatVersion: >= 2, RuntimeIdentifierPackages.Count: > 0 })
            {
                List<DotnetToolResolvedTarget> ridTargets = await ResolveV2PointerTargetsAsync(
                    scopeKey,
                    version,
                    preferredTfm,
                    pointerSettings,
                    listFilesAsync,
                    readTextEntryAsync,
                    logger,
                    cancellationToken).ConfigureAwait(false);

                List<string> cmdNames = pointerSettings.Commands
                    .Select(c => DotnetToolInspector.StripExeSuffix(c.Name))
                    .Concat(ridTargets.Select(t => t.CommandName))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                return new DotnetToolPackageAnalysis(
                    IsDotnetTool: true,
                    IsStandaloneRidPackage: false,
                    Targets: ridTargets,
                    CommandNames: cmdNames);
            }
        }

        // Classic Version="1" DotnetTool (or RID-specific payload directly inside the package).
        List<DotnetToolResolvedTarget> v1Targets = await ResolveV1TargetsAsync(
            scopeKey,
            packageId,
            version,
            preferredTfm,
            files,
            settingsEntries,
            readTextEntryAsync,
            cancellationToken).ConfigureAwait(false);

        List<string> commands = v1Targets
            .Select(t => t.CommandName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new DotnetToolPackageAnalysis(
            IsDotnetTool: true,
            IsStandaloneRidPackage: false,
            Targets: v1Targets,
            CommandNames: commands);
    }

    public static List<DeterministicZipInput> BuildZipInputs(
        DotnetToolResolvedTarget target,
        Func<string, string, CancellationToken, Task<Stream>> openEntryStreamAsync)
    {
        List<DeterministicZipInput> inputs = [];
        HashSet<string> relativePaths = new(StringComparer.OrdinalIgnoreCase);

        foreach (FeedArchiveFileEntry entry in target.PayloadFiles)
        {
            string rel = entry.Path.StartsWith(target.FolderPrefix, StringComparison.OrdinalIgnoreCase)
                ? entry.Path[target.FolderPrefix.Length..]
                : entry.Path.TrimStart('/');
            rel = rel.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(rel))
            {
                continue;
            }

            relativePaths.Add(rel);
            string capturedPath = entry.Path;
            inputs.Add(new DeterministicZipInput(
                rel,
                ct => openEntryStreamAsync(target.SourcePackageId, capturedPath, ct)));
        }

        if (target.NeedsAppHost && !relativePaths.Contains(target.CommandExeFileName))
        {
            byte[] appHostBytes = DotnetAppHostBuilder.BuildAppHost(target.Architecture, target.EntryPoint);
            inputs.Add(new DeterministicZipInput(
                target.CommandExeFileName,
                _ => Task.FromResult<Stream>(new MemoryStream(appHostBytes, writable: false))));
        }

        return inputs;
    }

    private static async Task<List<DotnetToolResolvedTarget>> ResolveV2PointerTargetsAsync(
        string scopeKey,
        string version,
        string? preferredTfm,
        ParsedDotnetToolSettings pointerSettings,
        Func<string, string, CancellationToken, Task<IReadOnlyList<FeedArchiveFileEntry>>> listFilesAsync,
        Func<string, string, string, CancellationToken, Task<string?>> readTextEntryAsync,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        List<DotnetToolResolvedTarget> targets = [];
        HashSet<string> coveredArchs = new(StringComparer.OrdinalIgnoreCase);

        // Prefer explicit Windows RID sub-packages first, then fall back to "any" for uncovered architectures.
        IEnumerable<DotnetToolRidReference> orderedRids = pointerSettings.RuntimeIdentifierPackages
            .Where(r => DotnetToolInspector.MapRidToWinGetArchitectures(r.RuntimeIdentifier).Count > 0)
            .OrderBy(r => r.RuntimeIdentifier.Equals("any", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(r => r.RuntimeIdentifier, StringComparer.OrdinalIgnoreCase);

        foreach (DotnetToolRidReference ridRef in orderedRids)
        {
            IReadOnlyList<string> candidateArchs = DotnetToolInspector.MapRidToWinGetArchitectures(ridRef.RuntimeIdentifier)
                .Where(a => !coveredArchs.Contains(a))
                .ToList();
            if (candidateArchs.Count == 0)
            {
                continue;
            }

            try
            {
                IReadOnlyList<FeedArchiveFileEntry> subFiles = await listFilesAsync(ridRef.PackageId, version, cancellationToken)
                    .ConfigureAwait(false);
                IReadOnlyList<DotnetToolTfmRidEntry> subEntries = DotnetToolInspector.FindToolSettingsEntries(subFiles);
                List<DotnetToolResolvedTarget> subTargets = await ResolveV1TargetsAsync(
                    scopeKey,
                    ridRef.PackageId,
                    version,
                    preferredTfm,
                    subFiles,
                    subEntries,
                    readTextEntryAsync,
                    cancellationToken,
                    allowedArchitectures: candidateArchs).ConfigureAwait(false);

                foreach (DotnetToolResolvedTarget t in subTargets)
                {
                    if (coveredArchs.Add(t.Architecture))
                    {
                        targets.Add(t);
                    }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(
                    ex,
                    "Failed resolving RID sub-package '{RidPackageId}'@{Version} for RID '{Rid}'; continuing.",
                    ridRef.PackageId, version, ridRef.RuntimeIdentifier);
            }
        }

        return targets;
    }

    private static async Task<List<DotnetToolResolvedTarget>> ResolveV1TargetsAsync(
        string scopeKey,
        string sourcePackageId,
        string version,
        string? preferredTfm,
        IReadOnlyList<FeedArchiveFileEntry> files,
        IReadOnlyList<DotnetToolTfmRidEntry> settingsEntries,
        Func<string, string, string, CancellationToken, Task<string?>> readTextEntryAsync,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? allowedArchitectures = null)
    {
        List<DotnetToolResolvedTarget> targets = [];
        HashSet<string> coveredArchs = new(StringComparer.OrdinalIgnoreCase);

        // Group by RID, preferring explicit win-* RIDs over "any".
        IEnumerable<IGrouping<string, DotnetToolTfmRidEntry>> ridGroups = settingsEntries
            .Where(e => DotnetToolInspector.MapRidToWinGetArchitectures(e.RuntimeIdentifier).Count > 0)
            .GroupBy(e => e.RuntimeIdentifier, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key.Equals("any", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (IGrouping<string, DotnetToolTfmRidEntry> group in ridGroups)
        {
            DotnetToolTfmRidEntry? best = DotnetToolInspector.SelectBestEntryForRid(group, preferredTfm);
            if (best is null)
            {
                continue;
            }

            string? settingsXml = await readTextEntryAsync(sourcePackageId, version, best.SettingsPath, cancellationToken)
                .ConfigureAwait(false);
            ParsedDotnetToolSettings? parsed = settingsXml is not null
                ? DotnetToolInspector.ParseDotnetToolSettings(settingsXml)
                : null;
            DotnetToolCommandInfo? primaryCmd = parsed?.Commands.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.EntryPoint));
            if (primaryCmd is null || string.IsNullOrWhiteSpace(primaryCmd.EntryPoint))
            {
                continue;
            }

            bool needsAppHost = string.Equals(primaryCmd.Runner, "dotnet", StringComparison.OrdinalIgnoreCase);
            IReadOnlyList<PackageDependencyDto> runtimeDeps = [];
            if (needsAppHost)
            {
                string? runtimeConfigPath = DotnetToolInspector.BuildRuntimeConfigPath(best.FolderPrefix, primaryCmd.EntryPoint);
                if (!string.IsNullOrWhiteSpace(runtimeConfigPath)
                    && files.Any(f => string.Equals(f.Path, runtimeConfigPath, StringComparison.OrdinalIgnoreCase)))
                {
                    string? rcJson = await readTextEntryAsync(sourcePackageId, version, runtimeConfigPath, cancellationToken)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(rcJson))
                    {
                        runtimeDeps = DotnetToolInspector.ParseRuntimeConfigDependencies(rcJson);
                    }
                }
            }

            List<FeedArchiveFileEntry> payloadFiles = files
                .Where(f => f.Path.StartsWith(best.FolderPrefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (payloadFiles.Count == 0)
            {
                continue;
            }

            string cleanCommandName = DotnetToolInspector.StripExeSuffix(primaryCmd.Name);
            string commandExeFileName = needsAppHost
                ? DotnetToolInspector.SanitizeCommandFileName(primaryCmd.Name)
                : primaryCmd.EntryPoint.Replace('\\', '/').TrimStart('/');

            foreach (string arch in DotnetToolInspector.MapRidToWinGetArchitectures(best.RuntimeIdentifier))
            {
                if (allowedArchitectures is not null && !allowedArchitectures.Contains(arch, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!coveredArchs.Add(arch))
                {
                    continue;
                }

                string targetKey = BuildTargetKey(scopeKey, sourcePackageId, best.TargetFramework, best.RuntimeIdentifier, arch, cleanCommandName);
                targets.Add(new DotnetToolResolvedTarget(
                    SourcePackageId: sourcePackageId,
                    Architecture: arch,
                    TargetFramework: best.TargetFramework,
                    RuntimeIdentifier: best.RuntimeIdentifier,
                    FolderPrefix: best.FolderPrefix,
                    CommandName: cleanCommandName,
                    CommandExeFileName: commandExeFileName,
                    EntryPoint: primaryCmd.EntryPoint,
                    NeedsAppHost: needsAppHost,
                    TargetKey: targetKey,
                    PayloadFiles: payloadFiles,
                    RuntimeDependencies: runtimeDeps));
            }
        }

        return targets;
    }

    private static string BuildTargetKey(
        string scopeKey,
        string sourcePackageId,
        string tfm,
        string rid,
        string arch,
        string commandName)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"dotnettool|{scopeKey.ToLowerInvariant()}|{sourcePackageId.ToLowerInvariant()}|{tfm.ToLowerInvariant()}|{rid.ToLowerInvariant()}|{arch.ToLowerInvariant()}|{commandName.ToLowerInvariant()}"));
        return Convert.ToHexStringLower(hash)[..16];
    }
}
