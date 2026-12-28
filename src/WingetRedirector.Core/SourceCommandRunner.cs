using System.Text.Json;
using Shmuelie.Dsc.Hosting;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Dsc;

namespace WingetRedirector.Core;

public static class SourceCommandRunner
{
    public static int Run(
        string[] sourceArgs,
        string defaultConfigPath,
        TextWriter stdout,
        TextWriter stderr,
        IExternalProcessRunner? processRunner = null,
        IPolicyRegistryReader? policyRegistryReader = null,
        string? machineConfigPath = null)
    {
        return RunAsync(sourceArgs, defaultConfigPath, stdout, stderr, processRunner, policyRegistryReader, machineConfigPath)
            .GetAwaiter()
            .GetResult();
    }

    public static Task<int> RunAsync(
        string[] sourceArgs,
        string defaultConfigPath,
        TextWriter stdout,
        TextWriter stderr,
        IExternalProcessRunner? processRunner = null,
        CancellationToken cancellationToken = default)
        => RunAsync(sourceArgs, defaultConfigPath, stdout, stderr, processRunner, policyRegistryReader: null, machineConfigPath: null, cancellationToken);

    public static async Task<int> RunAsync(
        string[] sourceArgs,
        string defaultConfigPath,
        TextWriter stdout,
        TextWriter stderr,
        IExternalProcessRunner? processRunner,
        IPolicyRegistryReader? policyRegistryReader,
        string? machineConfigPath = null,
        CancellationToken cancellationToken = default)
    {
        if (sourceArgs.Length == 0
            || sourceArgs[0].Equals("--help", StringComparison.OrdinalIgnoreCase)
            || sourceArgs[0].Equals("-h", StringComparison.OrdinalIgnoreCase)
            || sourceArgs[0].Equals("-?", StringComparison.OrdinalIgnoreCase))
        {
            PrintUsage(stdout);
            return 0;
        }

        string action = sourceArgs[0].ToLowerInvariant();
        if (action is not ("add" or "remove" or "status"))
        {
            stderr.WriteLine($"Unknown source subcommand '{sourceArgs[0]}'. Expected: add, remove, status.");
            return 2;
        }

        string? configOverride = null;
        string? nameOverride = null;
        string? urlOverride = null;
        string? trustLevel = null;
        bool explicitSource = false;
        bool allowElevate = false;
        bool forceReplace = false;
        bool outputJson = false;

        try
        {
            for (int i = 1; i < sourceArgs.Length; i++)
            {
                string arg = sourceArgs[i];
                if (arg.Equals("--help", StringComparison.OrdinalIgnoreCase)
                    || arg.Equals("-h", StringComparison.OrdinalIgnoreCase)
                    || arg.Equals("-?", StringComparison.OrdinalIgnoreCase))
                {
                    PrintUsage(stdout);
                    return 0;
                }
                else if (TryReadOption(sourceArgs, ref i, "--config", "-c", out string? cfgVal))
                {
                    configOverride = cfgVal;
                }
                else if (TryReadOption(sourceArgs, ref i, "--name", "-n", out string? nameVal))
                {
                    nameOverride = nameVal;
                }
                else if (TryReadOption(sourceArgs, ref i, "--url", "-a", out string? urlVal))
                {
                    urlOverride = urlVal;
                }
                else if (TryReadOption(sourceArgs, ref i, "--trust-level", null, out string? trustVal))
                {
                    trustLevel = trustVal;
                }
                else if (arg.Equals("--explicit", StringComparison.OrdinalIgnoreCase))
                {
                    explicitSource = true;
                }
                else if (arg.Equals("--elevate", StringComparison.OrdinalIgnoreCase))
                {
                    allowElevate = true;
                }
                else if (arg.Equals("--force", StringComparison.OrdinalIgnoreCase))
                {
                    forceReplace = true;
                }
                else if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase))
                {
                    outputJson = true;
                }
                else
                {
                    stderr.WriteLine($"Unrecognized option '{arg}'.");
                    return 2;
                }
            }
        }
        catch (ArgumentException ex)
        {
            stderr.WriteLine(ex.Message);
            return 2;
        }

        RedirectorOptions options;
        try
        {
            string effectiveConfigPath = string.IsNullOrWhiteSpace(configOverride)
                ? defaultConfigPath
                : Environment.ExpandEnvironmentVariables(configOverride.Trim());
            EffectiveConfigurationResult effective = PolicyConfigurationResolver.ResolveFromFiles(
                userConfigPath: effectiveConfigPath,
                bundledConfigPath: null,
                machineConfigPath: machineConfigPath,
                registryReader: policyRegistryReader,
                validateResult: false);
            options = effective.Options;
        }
        catch (PolicyConfigurationException ex)
        {
            stderr.WriteLine(ex.Message);
            return DscHostExitCodes.InvalidInput;
        }
        catch (DscResourceInputException ex)
        {
            stderr.WriteLine(ex.Message);
            return DscHostExitCodes.InvalidInput;
        }
        catch (IOException ex)
        {
            stderr.WriteLine(ex.Message);
            return DscHostExitCodes.Error;
        }

        string effectiveName = string.IsNullOrWhiteSpace(nameOverride) ? options.SourceIdentifier : nameOverride.Trim();
        string effectiveUrl = string.IsNullOrWhiteSpace(urlOverride) ? $"https://localhost:{options.Port}" : urlOverride.Trim();
        var manager = new WinGetSourceManager(processRunner);

        try
        {
            switch (action)
            {
                case "status":
                {
                    WinGetSourceStatusOutput status = await manager
                        .GetStatusAsync(effectiveName, effectiveUrl, cancellationToken)
                        .ConfigureAwait(false);

                    if (outputJson)
                    {
                        stdout.WriteLine(JsonSerializer.Serialize(status, DscJsonContext.Default.WinGetSourceStatusOutput));
                    }
                    else if (!status.Registered)
                    {
                        stdout.WriteLine($"WinGet source '{status.Name}' is NOT registered (expected {status.ExpectedUrl}).");
                    }
                    else if (status.UrlMatches)
                    {
                        stdout.WriteLine($"WinGet source '{status.Name}' is registered: {status.RegisteredUrl} ({status.RegisteredType}).");
                    }
                    else
                    {
                        stdout.WriteLine($"WinGet source '{status.Name}' is registered with a different URL: {status.RegisteredUrl} (expected {status.ExpectedUrl}).");
                    }

                    return status.Registered && status.UrlMatches ? 0 : 1;
                }

                case "add":
                {
                    var req = new WinGetSourceRegistrationRequest(
                        Name: effectiveName,
                        Url: effectiveUrl,
                        HeaderSecret: options.CallerHeaderSecret,
                        Explicit: explicitSource,
                        TrustLevel: trustLevel,
                        AcceptSourceAgreements: true);

                    WinGetSourceOperationResult result = await manager
                        .AddSourceAsync(req, allowElevationPrompt: allowElevate, forceReplace: forceReplace, cancellationToken)
                        .ConfigureAwait(false);

                    if (result.Status is WinGetSourceOperationStatus.Succeeded or WinGetSourceOperationStatus.AlreadyRegistered)
                    {
                        stdout.WriteLine(result.Message);
                        return 0;
                    }

                    stderr.WriteLine(result.Message);
                    return result.ExitCode == 0 ? 1 : result.ExitCode;
                }

                case "remove":
                {
                    WinGetSourceOperationResult result = await manager
                        .RemoveSourceAsync(effectiveName, allowElevationPrompt: allowElevate, cancellationToken)
                        .ConfigureAwait(false);

                    if (result.Status is WinGetSourceOperationStatus.Succeeded or WinGetSourceOperationStatus.NotRegistered)
                    {
                        stdout.WriteLine(result.Message);
                        return 0;
                    }

                    stderr.WriteLine(result.Message);
                    return result.ExitCode == 0 ? 1 : result.ExitCode;
                }

                default:
                    return 2;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stderr.WriteLine($"WinGet source operation failed: {ex.Message}");
            return 1;
        }
    }

    private static bool TryReadOption(string[] args, ref int index, string longName, string? shortName, out string? value)
    {
        string arg = args[index];
        if (arg.Equals(longName, StringComparison.OrdinalIgnoreCase)
            || (shortName is not null && arg.Equals(shortName, StringComparison.OrdinalIgnoreCase)))
        {
            if (index + 1 >= args.Length)
            {
                throw new ArgumentException($"Option '{arg}' requires a value.");
            }

            value = args[++index];
            return true;
        }

        if (arg.StartsWith(longName + "=", StringComparison.OrdinalIgnoreCase))
        {
            value = arg[(longName.Length + 1)..];
            return true;
        }

        value = null;
        return false;
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("""
            Usage: wlr source <add|remove|status> [options]

            Subcommands:
              add               Register this redirector as a Microsoft.Rest WinGet source
              remove            Unregister the configured WinGet source
              status            Check whether the configured WinGet source is registered

            Options:
              -n, --name <NAME>         Override WinGet source name (default: Redirector:SourceIdentifier)
              -a, --url <URL>           Override source HTTPS URL (default: https://localhost:<Port>)
              -c, --config <PATH>       Override appsettings.json path
              --explicit                Register source as explicit (add only)
              --trust-level <LEVEL>     Set WinGet trust level: none or trusted (add only)
              --force                   Replace existing source if already registered (add only)
              --elevate                 Prompt for UAC elevation when not running as administrator
              --json                    Emit status as JSON (status only)
            """);
    }
}
