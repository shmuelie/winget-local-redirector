using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Core.NuGet;

internal enum DotnetToolPackageKind
{
    None = 0,
    ClassicOrRidV1 = 1,
    RidPointerV2 = 2,
}

internal sealed record DotnetToolCommandInfo(
    string Name,
    string? EntryPoint,
    string Runner);

internal sealed record DotnetToolRidReference(
    string RuntimeIdentifier,
    string PackageId);

internal sealed record ParsedDotnetToolSettings(
    int FormatVersion,
    IReadOnlyList<DotnetToolCommandInfo> Commands,
    IReadOnlyList<DotnetToolRidReference> RuntimeIdentifierPackages);

internal sealed record DotnetToolTfmRidEntry(
    string TargetFramework,
    string RuntimeIdentifier,
    string FolderPrefix,
    string SettingsPath);

internal sealed record DotnetToolResolvedPayload(
    string TargetFramework,
    string RuntimeIdentifier,
    string FolderPrefix,
    DotnetToolCommandInfo Command,
    IReadOnlyList<PackageDependencyDto> RuntimeDependencies);

internal static partial class DotnetToolInspector
{
    public const string DotnetToolPackageType = "DotnetTool";
    public const string DotnetToolRidPackageType = "DotnetToolRidPackage";
    public const string SettingsFileName = "DotnetToolSettings.xml";

    [GeneratedRegex(@"^net(?<major>\d+)\.(?<minor>\d+)(?:-(?<platform>[a-zA-Z0-9._-]+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ModernNetTfmRegex();

    [GeneratedRegex(@"^netcoreapp(?<major>\d+)\.(?<minor>\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NetCoreAppTfmRegex();

    [GeneratedRegex(@"^(?<major>\d+)\.(?<minor>\d+)(?:\.(?<patch>\d+))?(?<prerelease>-[0-9A-Za-z.-]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex SemVerPrefixRegex();

    public static bool HasPackageType(IReadOnlyList<string>? packageTypes, string targetType)
        => packageTypes is not null
            && packageTypes.Any(pt => string.Equals(pt, targetType, StringComparison.OrdinalIgnoreCase));

    public static bool IsDotnetToolRidPackage(IReadOnlyList<string>? packageTypes)
        => HasPackageType(packageTypes, DotnetToolRidPackageType);

    public static IReadOnlyList<DotnetToolTfmRidEntry> FindToolSettingsEntries(IReadOnlyList<FeedArchiveFileEntry> files)
    {
        List<DotnetToolTfmRidEntry> results = [];
        foreach (FeedArchiveFileEntry file in files)
        {
            string trimmed = file.Path.TrimStart('/');
            string[] segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
            // Expected layout: tools/<tfm>/<rid>/DotnetToolSettings.xml
            if (segments.Length == 4
                && segments[0].Equals("tools", StringComparison.OrdinalIgnoreCase)
                && segments[3].Equals(SettingsFileName, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new DotnetToolTfmRidEntry(
                    TargetFramework: segments[1],
                    RuntimeIdentifier: segments[2],
                    FolderPrefix: $"/tools/{segments[1]}/{segments[2]}/",
                    SettingsPath: file.Path));
            }
        }

        return results;
    }

    public static ParsedDotnetToolSettings? ParseDotnetToolSettings(string xmlContent)
    {
        if (string.IsNullOrWhiteSpace(xmlContent))
        {
            return null;
        }

        try
        {
            XDocument doc = XDocument.Parse(xmlContent);
            XElement? root = doc.Root;
            if (root is null || !root.Name.LocalName.Equals("DotNetCliTool", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            int formatVersion = 1;
            string? verAttr = root.Attribute("Version")?.Value;
            if (!string.IsNullOrWhiteSpace(verAttr) && int.TryParse(verAttr.Trim(), out int parsedVer))
            {
                formatVersion = parsedVer;
            }

            List<DotnetToolCommandInfo> commands = [];
            XElement? commandsEl = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("Commands", StringComparison.OrdinalIgnoreCase));
            if (commandsEl is not null)
            {
                foreach (XElement cmdEl in commandsEl.Elements().Where(e => e.Name.LocalName.Equals("Command", StringComparison.OrdinalIgnoreCase)))
                {
                    string? name = cmdEl.Attribute("Name")?.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    string? entryPoint = cmdEl.Attribute("EntryPoint")?.Value?.Trim();
                    string runner = cmdEl.Attribute("Runner")?.Value?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(runner) && !string.IsNullOrWhiteSpace(entryPoint))
                    {
                        runner = entryPoint.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? "dotnet" : "executable";
                    }

                    commands.Add(new DotnetToolCommandInfo(name, string.IsNullOrWhiteSpace(entryPoint) ? null : entryPoint, runner));
                }
            }

            List<DotnetToolRidReference> ridPackages = [];
            XElement? ridContainer = root.Elements().FirstOrDefault(e =>
                e.Name.LocalName.Equals("RuntimeIdentifierPackages", StringComparison.OrdinalIgnoreCase));
            if (ridContainer is not null)
            {
                foreach (XElement ridEl in ridContainer.Elements().Where(e =>
                    e.Name.LocalName.Equals("RuntimeIdentifierPackage", StringComparison.OrdinalIgnoreCase)))
                {
                    string? rid = ridEl.Attribute("RuntimeIdentifier")?.Value?.Trim();
                    string? id = ridEl.Attribute("Id")?.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(rid) && !string.IsNullOrWhiteSpace(id))
                    {
                        ridPackages.Add(new DotnetToolRidReference(rid, id));
                    }
                }
            }

            if (commands.Count == 0 && ridPackages.Count == 0)
            {
                return null;
            }

            return new ParsedDotnetToolSettings(formatVersion, commands, ridPackages);
        }
        catch
        {
            return null;
        }
    }

    public static DotnetToolTfmRidEntry? SelectBestEntryForRid(
        IEnumerable<DotnetToolTfmRidEntry> entries,
        string? preferredTfm = null)
    {
        List<DotnetToolTfmRidEntry> list = entries.ToList();
        if (list.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferredTfm))
        {
            DotnetToolTfmRidEntry? exact = list.FirstOrDefault(e =>
                string.Equals(e.TargetFramework, preferredTfm.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        return list
            .Where(e => IsWindowsCompatibleTfm(e.TargetFramework))
            .OrderByDescending(e => RankTfm(e.TargetFramework))
            .ThenBy(e => e.TargetFramework, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    public static IReadOnlyList<string> MapRidToWinGetArchitectures(string rid)
        => rid.Trim().ToLowerInvariant() switch
        {
            "win-x64" => ["x64"],
            "win-arm64" => ["arm64"],
            "win-x86" => ["x86"],
            "any" or "win" => ["x64", "arm64", "x86"],
            _ => [],
        };

    public static string? BuildRuntimeConfigPath(string folderPrefix, string entryPoint)
    {
        if (string.IsNullOrWhiteSpace(entryPoint))
        {
            return null;
        }

        string cleaned = entryPoint.Replace('\\', '/').TrimStart('/');
        string? dir = Path.GetDirectoryName(cleaned)?.Replace('\\', '/');
        string stem = Path.GetFileNameWithoutExtension(cleaned);
        if (string.IsNullOrWhiteSpace(stem))
        {
            return null;
        }

        string relative = string.IsNullOrEmpty(dir)
            ? $"{stem}.runtimeconfig.json"
            : $"{dir}/{stem}.runtimeconfig.json";
        return $"{folderPrefix.TrimEnd('/')}/{relative}";
    }

    public static IReadOnlyList<PackageDependencyDto> ParseRuntimeConfigDependencies(string jsonContent)
    {
        if (string.IsNullOrWhiteSpace(jsonContent))
        {
            return [];
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonContent, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("runtimeOptions", out JsonElement runtimeOptions)
                || runtimeOptions.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            List<(string Name, string Version)> rawFrameworks = [];

            if (runtimeOptions.TryGetProperty("framework", out JsonElement singleFw)
                && singleFw.ValueKind == JsonValueKind.Object)
            {
                TryAddFramework(singleFw, rawFrameworks);
            }

            if (runtimeOptions.TryGetProperty("frameworks", out JsonElement fwArray)
                && fwArray.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in fwArray.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        TryAddFramework(item, rawFrameworks);
                    }
                }
            }

            if (rawFrameworks.Count == 0)
            {
                return [];
            }

            Dictionary<string, PackageDependencyDto> byId = new(StringComparer.OrdinalIgnoreCase);
            foreach ((string name, string version) in rawFrameworks)
            {
                PackageDependencyDto? mapped = MapSharedFrameworkToPackageDependency(name, version);
                if (mapped is null)
                {
                    continue;
                }

                if (!byId.TryGetValue(mapped.PackageIdentifier, out PackageDependencyDto? existing)
                    || CompareVersionStrings(mapped.MinimumVersion, existing.MinimumVersion) > 0)
                {
                    byId[mapped.PackageIdentifier] = mapped;
                }
            }

            return byId.Values
                .OrderBy(d => d.PackageIdentifier, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static PackageDependencyDto? MapSharedFrameworkToPackageDependency(string frameworkName, string version)
    {
        string? prefix = frameworkName.Trim() switch
        {
            "Microsoft.NETCore.App" => "Microsoft.DotNet.Runtime",
            "Microsoft.WindowsDesktop.App" => "Microsoft.DotNet.DesktopRuntime",
            "Microsoft.AspNetCore.App" => "Microsoft.DotNet.AspNetCore",
            _ => null,
        };

        if (prefix is null)
        {
            return null;
        }

        Match m = SemVerPrefixRegex().Match(version.Trim());
        if (!m.Success)
        {
            return null;
        }

        int major = int.Parse(m.Groups["major"].Value);
        int minor = int.Parse(m.Groups["minor"].Value);
        int patch = m.Groups["patch"].Success ? int.Parse(m.Groups["patch"].Value) : 0;
        bool isPrerelease = m.Groups["prerelease"].Success;

        string channelSuffix;
        if (isPrerelease && major >= 11)
        {
            channelSuffix = "Preview";
        }
        else if (major < 5)
        {
            channelSuffix = $"{major}_{minor}";
        }
        else
        {
            channelSuffix = major.ToString();
        }

        string minVersion = isPrerelease
            ? version.Trim()
            : $"{major}.{minor}.{patch}";

        return new PackageDependencyDto
        {
            PackageIdentifier = $"{prefix}.{channelSuffix}",
            MinimumVersion = minVersion,
        };
    }

    public static string SanitizeCommandFileName(string commandName)
    {
        string name = Path.GetFileName(commandName.Trim());
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return name;
        }

        return name + ".exe";
    }

    public static string StripExeSuffix(string commandName)
    {
        string name = Path.GetFileName(commandName.Trim());
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name[..^4]
            : name;
    }

    private static void TryAddFramework(JsonElement fwObj, List<(string Name, string Version)> target)
    {
        if (fwObj.TryGetProperty("name", out JsonElement nameEl)
            && nameEl.ValueKind == JsonValueKind.String
            && fwObj.TryGetProperty("version", out JsonElement verEl)
            && verEl.ValueKind == JsonValueKind.String)
        {
            string? name = nameEl.GetString()?.Trim();
            string? ver = verEl.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(ver))
            {
                target.Add((name, ver));
            }
        }
    }

    private static bool IsWindowsCompatibleTfm(string tfm)
    {
        if (tfm.Equals("any", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        Match m = ModernNetTfmRegex().Match(tfm.Trim());
        if (m.Success)
        {
            if (!m.Groups["platform"].Success)
            {
                return true;
            }

            return m.Groups["platform"].Value.StartsWith("windows", StringComparison.OrdinalIgnoreCase);
        }

        return NetCoreAppTfmRegex().IsMatch(tfm.Trim());
    }

    private static (int Generation, int Major, int Minor, int PlatformRank) RankTfm(string tfm)
    {
        Match modern = ModernNetTfmRegex().Match(tfm.Trim());
        if (modern.Success)
        {
            int major = int.Parse(modern.Groups["major"].Value);
            int minor = int.Parse(modern.Groups["minor"].Value);
            int platformRank = modern.Groups["platform"].Success ? 2 : 1; // prefer windows-specific TFM when same version
            return (2, major, minor, platformRank);
        }

        Match core = NetCoreAppTfmRegex().Match(tfm.Trim());
        if (core.Success)
        {
            return (1, int.Parse(core.Groups["major"].Value), int.Parse(core.Groups["minor"].Value), 1);
        }

        return (0, 0, 0, 0);
    }

    private static int CompareVersionStrings(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a)) return string.IsNullOrWhiteSpace(b) ? 0 : -1;
        if (string.IsNullOrWhiteSpace(b)) return 1;

        Match ma = SemVerPrefixRegex().Match(a);
        Match mb = SemVerPrefixRegex().Match(b);
        if (ma.Success && mb.Success)
        {
            int cmp = int.Parse(ma.Groups["major"].Value).CompareTo(int.Parse(mb.Groups["major"].Value));
            if (cmp != 0) return cmp;
            cmp = int.Parse(ma.Groups["minor"].Value).CompareTo(int.Parse(mb.Groups["minor"].Value));
            if (cmp != 0) return cmp;
            int pa = ma.Groups["patch"].Success ? int.Parse(ma.Groups["patch"].Value) : 0;
            int pb = mb.Groups["patch"].Success ? int.Parse(mb.Groups["patch"].Value) : 0;
            if (pa != pb) return pa.CompareTo(pb);
        }

        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
