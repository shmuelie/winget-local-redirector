using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WingetRedirector.Core;

public sealed class WinGetSourceExportDto
{
    [JsonPropertyName("Name")]
    public string? Name { get; set; }

    [JsonPropertyName("Arg")]
    public string? Arg { get; set; }

    [JsonPropertyName("Type")]
    public string? Type { get; set; }

    [JsonPropertyName("Explicit")]
    public bool Explicit { get; set; }

    [JsonPropertyName("Identifier")]
    public string? Identifier { get; set; }
}

public sealed record WinGetRegisteredSource(
    string Name,
    string Arg,
    string Type,
    bool Explicit,
    string? Identifier);

public sealed record WinGetSourceRegistrationRequest(
    string Name,
    string Url,
    string? HeaderSecret = null,
    bool Explicit = false,
    string? TrustLevel = null,
    bool AcceptSourceAgreements = true);

public enum WinGetSourceOperationStatus
{
    Succeeded = 0,
    AlreadyRegistered = 1,
    NotRegistered = 2,
    ElevationRequired = 3,
    Cancelled = 4,
    Failed = 5,
}

public sealed record WinGetSourceOperationResult(
    WinGetSourceOperationStatus Status,
    string Message,
    int ExitCode = 0,
    WinGetRegisteredSource? ExistingSource = null);

public sealed class WinGetSourceStatusOutput
{
    public string Name { get; set; } = string.Empty;
    public string ExpectedUrl { get; set; } = string.Empty;
    public bool Registered { get; set; }
    public bool UrlMatches { get; set; }
    public string? RegisteredUrl { get; set; }
    public string? RegisteredType { get; set; }
    public bool Explicit { get; set; }
}

public sealed record ProcessRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool Cancelled = false,
    bool NotFound = false);

public interface IExternalProcessRunner
{
    bool IsElevated();

    Task<ProcessRunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        bool elevate,
        CancellationToken cancellationToken = default);
}

public sealed class WindowsExternalProcessRunner : IExternalProcessRunner
{
    private const int ErrorCancelled = 1223;
    private const int ErrorFileNotFound = 2;

    public bool IsElevated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public async Task<ProcessRunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        bool elevate,
        CancellationToken cancellationToken = default)
    {
        try
        {
            ProcessStartInfo psi;
            if (elevate)
            {
                psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = JoinWindowsArguments(arguments),
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
            }
            else
            {
                psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                foreach (string arg in arguments)
                {
                    psi.ArgumentList.Add(arg);
                }
            }

            using Process? process = Process.Start(psi);
            if (process is null)
            {
                return new ProcessRunResult(-1, string.Empty, $"Failed to start '{fileName}'.");
            }

            if (elevate)
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                return new ProcessRunResult(process.ExitCode, string.Empty, string.Empty);
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            return new ProcessRunResult(process.ExitCode, stdout, stderr);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new ProcessRunResult(ErrorCancelled, string.Empty, "Elevation was cancelled by the user.", Cancelled: true);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorFileNotFound)
        {
            return new ProcessRunResult(ErrorFileNotFound, string.Empty, $"Executable '{fileName}' was not found on PATH.", NotFound: true);
        }
    }

    internal static string JoinWindowsArguments(IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < arguments.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append(QuoteWindowsArgument(arguments[i]));
        }

        return sb.ToString();
    }

    internal static string QuoteWindowsArgument(string arg)
    {
        if (arg.Length == 0)
        {
            return "\"\"";
        }

        bool needsQuotes = arg.Any(c => char.IsWhiteSpace(c) || c == '"');
        if (!needsQuotes)
        {
            return arg;
        }

        var sb = new StringBuilder(arg.Length + 4);
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }

                sb.Append(c);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
        return sb.ToString();
    }
}

public sealed class WinGetSourceManager(IExternalProcessRunner? processRunner = null)
{
    public const string RestSourceType = "Microsoft.Rest";
    private const string WinGetExecutable = "winget.exe";

    private readonly IExternalProcessRunner _runner = processRunner ?? new WindowsExternalProcessRunner();

    public static IReadOnlyList<string> BuildAddArguments(WinGetSourceRegistrationRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Url);

        List<string> args =
        [
            "source",
            "add",
            "-n",
            request.Name.Trim(),
            "-a",
            request.Url.Trim(),
            "-t",
            RestSourceType,
            "--disable-interactivity",
        ];

        if (request.AcceptSourceAgreements)
        {
            args.Add("--accept-source-agreements");
        }

        if (!string.IsNullOrEmpty(request.HeaderSecret))
        {
            args.Add("--header");
            args.Add(request.HeaderSecret);
        }

        if (request.Explicit)
        {
            args.Add("--explicit");
        }

        if (!string.IsNullOrWhiteSpace(request.TrustLevel))
        {
            args.Add("--trust-level");
            args.Add(request.TrustLevel.Trim());
        }

        return args;
    }

    public static IReadOnlyList<string> BuildRemoveArguments(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return ["source", "remove", "-n", name.Trim(), "--disable-interactivity"];
    }

    public static string FormatCopyableAddCommand(string name, string url, string? headerSecret)
        => string.IsNullOrEmpty(headerSecret)
            ? $"winget source add -n \"{name}\" -a \"{url}\" -t \"{RestSourceType}\""
            : $"winget source add -n \"{name}\" -a \"{url}\" -t \"{RestSourceType}\" --header \"{headerSecret}\"";

    public static string FormatRedactedCommand(IReadOnlyList<string> args)
    {
        var sb = new StringBuilder("winget");
        for (int i = 0; i < args.Count; i++)
        {
            sb.Append(' ');
            if (i > 0 && args[i - 1].Equals("--header", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append("***");
            }
            else
            {
                sb.Append(WindowsExternalProcessRunner.QuoteWindowsArgument(args[i]));
            }
        }

        return sb.ToString();
    }

    public static IReadOnlyList<WinGetRegisteredSource> ParseExportOutput(string stdout)
    {
        List<WinGetRegisteredSource> sources = [];
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return sources;
        }

        foreach (string rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith('{'))
            {
                continue;
            }

            try
            {
                WinGetSourceExportDto? dto = JsonSerializer.Deserialize(line, DscJsonContext.Default.WinGetSourceExportDto);
                if (dto is not null && !string.IsNullOrWhiteSpace(dto.Name))
                {
                    sources.Add(new WinGetRegisteredSource(
                        dto.Name,
                        dto.Arg ?? string.Empty,
                        dto.Type ?? string.Empty,
                        dto.Explicit,
                        dto.Identifier));
                }
            }
            catch (JsonException)
            {
            }
        }

        return sources;
    }

    public async Task<IReadOnlyList<WinGetRegisteredSource>> GetRegisteredSourcesAsync(
        CancellationToken cancellationToken = default)
    {
        ProcessRunResult result = await _runner.RunAsync(
            WinGetExecutable,
            ["source", "export", "--disable-interactivity"],
            elevate: false,
            cancellationToken).ConfigureAwait(false);

        if (result.NotFound)
        {
            throw new InvalidOperationException("winget.exe was not found on PATH.");
        }

        if (result.ExitCode != 0)
        {
            string detail = SummarizeError(result);
            throw new InvalidOperationException($"'winget source export' failed (exit code {result.ExitCode}): {detail}");
        }

        return ParseExportOutput(result.StandardOutput);
    }

    public async Task<WinGetSourceStatusOutput> GetStatusAsync(
        string name,
        string expectedUrl,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<WinGetRegisteredSource> sources = await GetRegisteredSourcesAsync(cancellationToken).ConfigureAwait(false);
        WinGetRegisteredSource? existing = FindByName(sources, name);

        return new WinGetSourceStatusOutput
        {
            Name = name,
            ExpectedUrl = expectedUrl,
            Registered = existing is not null,
            UrlMatches = existing is not null && UrlsMatch(existing.Arg, expectedUrl),
            RegisteredUrl = existing?.Arg,
            RegisteredType = existing?.Type,
            Explicit = existing?.Explicit ?? false,
        };
    }

    public async Task<WinGetSourceOperationResult> AddSourceAsync(
        WinGetSourceRegistrationRequest request,
        bool allowElevationPrompt = false,
        bool forceReplace = false,
        CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out Uri? parsedUrl)
            || !string.Equals(parsedUrl.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return new WinGetSourceOperationResult(
                WinGetSourceOperationStatus.Failed,
                $"WinGet REST source URL '{request.Url}' must be a valid HTTPS URL.",
                ExitCode: 2);
        }

        IReadOnlyList<WinGetRegisteredSource> sources;
        try
        {
            sources = await GetRegisteredSourcesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return new WinGetSourceOperationResult(WinGetSourceOperationStatus.Failed, ex.Message, ExitCode: 1);
        }

        WinGetRegisteredSource? existing = FindByName(sources, request.Name);
        if (existing is not null)
        {
            bool urlMatches = UrlsMatch(existing.Arg, request.Url);
            if (!forceReplace)
            {
                if (urlMatches && string.Equals(existing.Type, RestSourceType, StringComparison.OrdinalIgnoreCase))
                {
                    return new WinGetSourceOperationResult(
                        WinGetSourceOperationStatus.AlreadyRegistered,
                        $"WinGet source '{request.Name}' is already registered for '{existing.Arg}'.",
                        ExitCode: 0,
                        ExistingSource: existing);
                }

                return new WinGetSourceOperationResult(
                    WinGetSourceOperationStatus.Failed,
                    $"WinGet source '{request.Name}' is already registered with '{existing.Arg}' (type '{existing.Type}'). Remove it first or pass --force.",
                    ExitCode: 1,
                    ExistingSource: existing);
            }

            WinGetSourceOperationResult removeResult = await RemoveSourceCoreAsync(
                request.Name,
                allowElevationPrompt,
                cancellationToken).ConfigureAwait(false);
            if (removeResult.Status is not (WinGetSourceOperationStatus.Succeeded or WinGetSourceOperationStatus.NotRegistered))
            {
                return removeResult;
            }
        }

        IReadOnlyList<string> addArgs = BuildAddArguments(request);
        bool elevate = !_runner.IsElevated() && allowElevationPrompt;
        ProcessRunResult run = await _runner.RunAsync(WinGetExecutable, addArgs, elevate, cancellationToken)
            .ConfigureAwait(false);

        if (run.Cancelled)
        {
            return new WinGetSourceOperationResult(
                WinGetSourceOperationStatus.Cancelled,
                "Adding WinGet source was cancelled at the UAC prompt.",
                ExitCode: run.ExitCode);
        }

        if (run.NotFound)
        {
            return new WinGetSourceOperationResult(
                WinGetSourceOperationStatus.Failed,
                run.StandardError,
                ExitCode: run.ExitCode);
        }

        if (run.ExitCode == 0)
        {
            return new WinGetSourceOperationResult(
                WinGetSourceOperationStatus.Succeeded,
                $"Added WinGet source '{request.Name}' ({request.Url}).",
                ExitCode: 0);
        }

        if (!_runner.IsElevated() && !elevate && IsElevationError(run))
        {
            return new WinGetSourceOperationResult(
                WinGetSourceOperationStatus.ElevationRequired,
                $"Adding a WinGet source requires administrator privileges. Run from an elevated shell (e.g., 'sudo wlr source add') or pass '--elevate'.",
                ExitCode: run.ExitCode);
        }

        string detail = SummarizeError(run);
        return new WinGetSourceOperationResult(
            WinGetSourceOperationStatus.Failed,
            $"Failed to add WinGet source '{request.Name}' (exit code {run.ExitCode}): {detail}",
            ExitCode: run.ExitCode);
    }

    public async Task<WinGetSourceOperationResult> RemoveSourceAsync(
        string name,
        bool allowElevationPrompt = false,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<WinGetRegisteredSource> sources;
        try
        {
            sources = await GetRegisteredSourcesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return new WinGetSourceOperationResult(WinGetSourceOperationStatus.Failed, ex.Message, ExitCode: 1);
        }

        WinGetRegisteredSource? existing = FindByName(sources, name);
        if (existing is null)
        {
            return new WinGetSourceOperationResult(
                WinGetSourceOperationStatus.NotRegistered,
                $"WinGet source '{name}' is not currently registered.",
                ExitCode: 0);
        }

        return await RemoveSourceCoreAsync(name, allowElevationPrompt, cancellationToken).ConfigureAwait(false);
    }

    private async Task<WinGetSourceOperationResult> RemoveSourceCoreAsync(
        string name,
        bool allowElevationPrompt,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> removeArgs = BuildRemoveArguments(name);
        bool elevate = !_runner.IsElevated() && allowElevationPrompt;
        ProcessRunResult run = await _runner.RunAsync(WinGetExecutable, removeArgs, elevate, cancellationToken)
            .ConfigureAwait(false);

        if (run.Cancelled)
        {
            return new WinGetSourceOperationResult(
                WinGetSourceOperationStatus.Cancelled,
                "Removing WinGet source was cancelled at the UAC prompt.",
                ExitCode: run.ExitCode);
        }

        if (run.NotFound)
        {
            return new WinGetSourceOperationResult(
                WinGetSourceOperationStatus.Failed,
                run.StandardError,
                ExitCode: run.ExitCode);
        }

        if (run.ExitCode == 0)
        {
            return new WinGetSourceOperationResult(
                WinGetSourceOperationStatus.Succeeded,
                $"Removed WinGet source '{name}'.",
                ExitCode: 0);
        }

        if (!_runner.IsElevated() && !elevate && IsElevationError(run))
        {
            return new WinGetSourceOperationResult(
                WinGetSourceOperationStatus.ElevationRequired,
                "Removing a WinGet source requires administrator privileges. Run from an elevated shell (e.g., 'sudo wlr source remove') or pass '--elevate'.",
                ExitCode: run.ExitCode);
        }

        string detail = SummarizeError(run);
        return new WinGetSourceOperationResult(
            WinGetSourceOperationStatus.Failed,
            $"Failed to remove WinGet source '{name}' (exit code {run.ExitCode}): {detail}",
            ExitCode: run.ExitCode);
    }

    internal static bool UrlsMatch(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        return string.Equals(
            left.Trim().TrimEnd('/'),
            right.Trim().TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);
    }

    private static WinGetRegisteredSource? FindByName(IReadOnlyList<WinGetRegisteredSource> sources, string name)
        => sources.FirstOrDefault(s => string.Equals(s.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool IsElevationError(ProcessRunResult run)
    {
        // 0x8A15002B (APPINSTALLER_CLI_ERROR_SOURCE_ADD_REQUIRES_ADMIN = -1978335189)
        // 0x800702E4 (ERROR_ELEVATION_REQUIRED) or 740
        if (run.ExitCode is -1978335189 or 740 or -2147024156 or -2147024891)
        {
            return true;
        }

        string combined = $"{run.StandardOutput}\n{run.StandardError}";
        return combined.Contains("administrator", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("elevation", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("access is denied", StringComparison.OrdinalIgnoreCase);
    }

    private static string SummarizeError(ProcessRunResult run)
    {
        string combined = string.IsNullOrWhiteSpace(run.StandardError)
            ? run.StandardOutput
            : run.StandardError;
        string trimmed = combined.Trim();
        return string.IsNullOrEmpty(trimmed) ? "No additional output from winget." : trimmed;
    }
}
