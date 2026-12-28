using System.Reflection;
using System.Text.Json;
using Shmuelie.Dsc.Hosting;
using Shmuelie.Dsc.Json;

namespace WingetRedirector.Core.Dsc;

public static class DscCommandRunner
{
    public const string DefaultExecutableName = "wlr.exe";

    private static readonly string[] CanonicalResourceNames =
    [
        "config",
        "settings",
        "package",
        "pipeline-source",
        "feed-package",
        "feed-source",
        "nuget-package",
        "nuget-source",
        "github-package",
        "github-source",
        "startup",
    ];

    public static IReadOnlyCollection<string> ResourceNames => CanonicalResourceNames;

    public static string DefaultVersion { get; } = (typeof(DscCommandRunner).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion
        ?? typeof(DscCommandRunner).Assembly.GetName().Version?.ToString()
        ?? "0.0.0").Split('+')[0];

    public static DscResourceHost CreateHost(
        string defaultConfigPath,
        string executableName = DefaultExecutableName,
        string? version = null,
        IStartupTaskService? startupTaskService = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultConfigPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(executableName);

        string effectiveVersion = string.IsNullOrWhiteSpace(version)
            ? DefaultVersion
            : version.Trim().Split('+')[0];

        return new DscResourceHostBuilder(executableName, effectiveVersion)
        {
            Description = "WinGet Local Redirector DSC v3 resources supporting CLI and JSON-RPC 2.0.",
        }
            .AddResource(new ConfigDscHandler(defaultConfigPath))
            .AddResource(new SettingsDscHandler(defaultConfigPath))
            .AddResource(new PackageDscHandler(defaultConfigPath))
            .AddResource(new PipelineSourceDscHandler(defaultConfigPath))
            .AddResource(new FeedPackageDscHandler(defaultConfigPath))
            .AddResource(new FeedSourceDscHandler(defaultConfigPath))
            .AddResource(new NuGetPackageDscHandler(defaultConfigPath))
            .AddResource(new NuGetSourceDscHandler(defaultConfigPath))
            .AddResource(new GitHubPackageDscHandler(defaultConfigPath))
            .AddResource(new GitHubSourceDscHandler(defaultConfigPath))
            .AddResource(new StartupDscHandler(defaultConfigPath, startupTaskService))
            .Build();
    }

    public static string GetManifestFileName(IDscResourceHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return $"shmuelie.wingetlocalredirector.{handler.CommandName}.dsc.resource.json";
    }

    public static DscResourceManifest CreateManifest(
        DscResourceHost host,
        IDscResourceHandler handler,
        DscManifestTransport transport = DscManifestTransport.Cli)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(handler);

        DscResourceManifest raw = host.CreateManifest(handler, transport);
        return raw with
        {
            JsonRpc = raw.JsonRpc is not null
                ? raw.JsonRpc with { Args = PrependString("dsc", raw.JsonRpc.Args) }
                : null,
            Get = raw.Get is not null
                ? raw.Get with { Args = PrependCommandArg("dsc", raw.Get.Args) }
                : null,
            Test = raw.Test is not null
                ? raw.Test with { Args = PrependCommandArg("dsc", raw.Test.Args) }
                : null,
            Set = raw.Set is not null
                ? raw.Set with { Args = PrependCommandArg("dsc", raw.Set.Args) }
                : null,
            Delete = raw.Delete is not null
                ? raw.Delete with { Args = PrependCommandArg("dsc", raw.Delete.Args) }
                : null,
            Export = raw.Export is not null
                ? raw.Export with { Args = PrependCommandArg("dsc", raw.Export.Args) }
                : null,
            ResourceSchema = raw.ResourceSchema?.Command is not null
                ? raw.ResourceSchema with
                {
                    Command = raw.ResourceSchema.Command with
                    {
                        Args = PrependCommandArg("dsc", raw.ResourceSchema.Command.Args),
                    },
                }
                : raw.ResourceSchema,
        };
    }

    public static DscResourceManifestList CreateManifestList(
        DscResourceHost host,
        DscManifestTransport transport = DscManifestTransport.Cli)
    {
        ArgumentNullException.ThrowIfNull(host);

        List<DscResourceManifest> manifests = new(host.Resources.Count);
        foreach (IDscResourceHandler handler in host.Resources)
        {
            manifests.Add(CreateManifest(host, handler, transport));
        }

        return new DscResourceManifestList { Resources = manifests };
    }

    public static int Run(
        string[] dscArgs,
        string defaultConfigPath,
        TextReader stdin,
        TextWriter stdout,
        TextWriter stderr,
        bool isStdinRedirected,
        string executableName = DefaultExecutableName,
        string? version = null,
        IStartupTaskService? startupTaskService = null)
        => RunAsync(dscArgs, defaultConfigPath, stdin, stdout, stderr, isStdinRedirected, executableName, version, startupTaskService)
            .GetAwaiter()
            .GetResult();

    public static async Task<int> RunAsync(
        string[] dscArgs,
        string defaultConfigPath,
        TextReader stdin,
        TextWriter stdout,
        TextWriter stderr,
        bool isStdinRedirected,
        string executableName = DefaultExecutableName,
        string? version = null,
        IStartupTaskService? startupTaskService = null,
        CancellationToken cancellationToken = default)
    {
        if (dscArgs.Length == 0 || IsHelpArg(dscArgs[0]))
        {
            PrintUsage(stdout);
            return DscHostExitCodes.Success;
        }

        if (dscArgs[0].Equals("manifest", StringComparison.OrdinalIgnoreCase))
        {
            return await RunManifestCommandAsync(
                dscArgs,
                defaultConfigPath,
                executableName,
                version,
                stdout,
                stderr).ConfigureAwait(false);
        }

        if (dscArgs[0].Equals("rpc", StringComparison.OrdinalIgnoreCase)
            || dscArgs[0].Equals("--jsonrpc", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryExtractCliOverrides(dscArgs, startIndex: 1, out string? rpcConfigPath, out string? rpcInput, out List<string> rpcForwarded, out string? rpcError))
            {
                await stderr.WriteLineAsync(rpcError).ConfigureAwait(false);
                return DscHostExitCodes.InvalidInput;
            }

            if (rpcInput is not null || rpcForwarded.Count > 0)
            {
                await stderr.WriteLineAsync("Command 'dsc rpc' only supports optional '--config <path>'.").ConfigureAwait(false);
                return DscHostExitCodes.InvalidInput;
            }

            string effectiveRpcConfig = ResolveCliConfigPath(rpcConfigPath, defaultConfigPath);
            DscResourceHost rpcHost = CreateHost(effectiveRpcConfig, executableName, version, startupTaskService);
            return await rpcHost.RunAsync(["rpc"], stdin, stdout, stderr, cancellationToken).ConfigureAwait(false);
        }

        if (dscArgs.Length < 2 || IsHelpArg(dscArgs[1]))
        {
            PrintUsage(stdout);
            return DscHostExitCodes.Success;
        }

        if (!TryExtractCliOverrides(dscArgs, startIndex: 2, out string? cliConfigPath, out string? cliInput, out List<string> forwardedOptions, out string? error))
        {
            await stderr.WriteLineAsync(error).ConfigureAwait(false);
            return DscHostExitCodes.InvalidInput;
        }

        string effectiveConfigPath = ResolveCliConfigPath(cliConfigPath, defaultConfigPath);
        DscResourceHost host = CreateHost(effectiveConfigPath, executableName, version, startupTaskService);

        string[] forwardedArgs = [dscArgs[0], dscArgs[1], .. forwardedOptions];
        string operation = dscArgs[1];

        TextReader effectiveStdin = stdin;
        StringReader? ownedReader = null;
        try
        {
            if (cliInput is not null)
            {
                ownedReader = new StringReader(cliInput);
                effectiveStdin = ownedReader;
            }
            else if (operation.Equals("get", StringComparison.OrdinalIgnoreCase))
            {
                if (!isStdinRedirected)
                {
                    ownedReader = new StringReader("{}");
                    effectiveStdin = ownedReader;
                }
                else
                {
                    string raw = await stdin.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                    ownedReader = new StringReader(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
                    effectiveStdin = ownedReader;
                }
            }
            else if (!isStdinRedirected && operation.Equals("export", StringComparison.OrdinalIgnoreCase))
            {
                ownedReader = new StringReader(string.Empty);
                effectiveStdin = ownedReader;
            }

            return await host.RunAsync(forwardedArgs, effectiveStdin, stdout, stderr, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ownedReader?.Dispose();
        }
    }

    private static async Task<int> RunManifestCommandAsync(
        string[] dscArgs,
        string defaultConfigPath,
        string defaultExecutableName,
        string? defaultVersion,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (dscArgs.Length < 2 || IsHelpArg(dscArgs[1]))
        {
            await stdout.WriteLineAsync(
                "Usage: wlr dsc manifest <list|print [--resource <name>] [--executable <exe>] [--version <ver>] [--transport <cli|both|jsonrpc>|--cli-only]|export --dir <path> [--bundle] [--executable <exe>] [--version <ver>] [--transport <cli|both|jsonrpc>|--cli-only]>")
                .ConfigureAwait(false);
            return DscHostExitCodes.Success;
        }

        string sub = dscArgs[1];
        string executableName = defaultExecutableName;
        string? version = defaultVersion;
        string? resourceFilter = null;
        string? dir = null;
        bool bundle = false;
        DscManifestTransport transport = DscManifestTransport.Cli;

        for (int i = 2; i < dscArgs.Length; i++)
        {
            string arg = dscArgs[i];
            if (TryReadOption(dscArgs, ref i, "--executable", out string? exeVal))
            {
                if (string.IsNullOrWhiteSpace(exeVal))
                {
                    await stderr.WriteLineAsync("Option '--executable' requires a value.").ConfigureAwait(false);
                    return DscHostExitCodes.InvalidInput;
                }

                executableName = exeVal;
            }
            else if (TryReadOption(dscArgs, ref i, "--version", out string? verVal))
            {
                if (string.IsNullOrWhiteSpace(verVal))
                {
                    await stderr.WriteLineAsync("Option '--version' requires a value.").ConfigureAwait(false);
                    return DscHostExitCodes.InvalidInput;
                }

                version = verVal;
            }
            else if (TryReadOption(dscArgs, ref i, "--resource", out string? resVal))
            {
                if (string.IsNullOrWhiteSpace(resVal))
                {
                    await stderr.WriteLineAsync("Option '--resource' requires a value.").ConfigureAwait(false);
                    return DscHostExitCodes.InvalidInput;
                }

                resourceFilter = resVal;
            }
            else if (TryReadOption(dscArgs, ref i, "--dir", out string? dirVal))
            {
                if (string.IsNullOrWhiteSpace(dirVal))
                {
                    await stderr.WriteLineAsync("Option '--dir' requires a directory path.").ConfigureAwait(false);
                    return DscHostExitCodes.InvalidInput;
                }

                dir = dirVal;
            }
            else if (arg.Equals("--bundle", StringComparison.OrdinalIgnoreCase))
            {
                bundle = true;
            }
            else if (arg.Equals("--cli-only", StringComparison.OrdinalIgnoreCase))
            {
                transport = DscManifestTransport.Cli;
            }
            else if (TryReadOption(dscArgs, ref i, "--transport", out string? transportVal))
            {
                if (!TryParseManifestTransport(transportVal, out transport))
                {
                    await stderr.WriteLineAsync($"Invalid transport '{transportVal}'. Expected 'cli', 'both', or 'jsonrpc'.").ConfigureAwait(false);
                    return DscHostExitCodes.InvalidInput;
                }
            }
            else
            {
                await stderr.WriteLineAsync($"Unknown option '{arg}'.").ConfigureAwait(false);
                return DscHostExitCodes.InvalidInput;
            }
        }

        DscResourceHost host = CreateHost(defaultConfigPath, executableName, version);

        if (sub.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            foreach (IDscResourceHandler handler in host.Resources)
            {
                await stdout.WriteLineAsync($"{handler.ResourceType}\t{handler.CommandName}").ConfigureAwait(false);
            }

            return DscHostExitCodes.Success;
        }

        if (sub.Equals("print", StringComparison.OrdinalIgnoreCase))
        {
            if (resourceFilter is not null)
            {
                IDscResourceHandler? match = FindHandler(host, resourceFilter);
                if (match is null)
                {
                    await stderr.WriteLineAsync($"Unknown resource '{resourceFilter}'.").ConfigureAwait(false);
                    return DscHostExitCodes.InvalidInput;
                }

                string singleJson = JsonSerializer.Serialize(
                    CreateManifest(host, match, transport),
                    DscJsonSerializerContext.Default.DscResourceManifest);
                await stdout.WriteLineAsync(singleJson).ConfigureAwait(false);
                return DscHostExitCodes.Success;
            }

            string bundleJson = JsonSerializer.Serialize(
                CreateManifestList(host, transport),
                DscJsonSerializerContext.Default.DscResourceManifestList);
            await stdout.WriteLineAsync(bundleJson).ConfigureAwait(false);
            return DscHostExitCodes.Success;
        }

        if (sub.Equals("export", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                await stderr.WriteLineAsync("Option '--dir <path>' is required for 'manifest export'.").ConfigureAwait(false);
                return DscHostExitCodes.InvalidInput;
            }

            Directory.CreateDirectory(dir);
            if (bundle)
            {
                string bundlePath = Path.Combine(dir, "shmuelie.wingetlocalredirector.dsc.manifests.json");
                string json = JsonSerializer.Serialize(
                    CreateManifestList(host, transport),
                    DscJsonSerializerContext.Default.DscResourceManifestList);
                DscFileUtilities.WriteAllTextUtf8NoBomAtomic(bundlePath, json + Environment.NewLine);
                await stdout.WriteLineAsync(bundlePath).ConfigureAwait(false);
            }
            else
            {
                foreach (IDscResourceHandler handler in host.Resources)
                {
                    string filePath = Path.Combine(dir, GetManifestFileName(handler));
                    string json = JsonSerializer.Serialize(
                        CreateManifest(host, handler, transport),
                        DscJsonSerializerContext.Default.DscResourceManifest);
                    DscFileUtilities.WriteAllTextUtf8NoBomAtomic(filePath, json + Environment.NewLine);
                    await stdout.WriteLineAsync(filePath).ConfigureAwait(false);
                }
            }

            return DscHostExitCodes.Success;
        }

        await stderr.WriteLineAsync($"Unknown manifest subcommand '{sub}'.").ConfigureAwait(false);
        return DscHostExitCodes.InvalidInput;
    }

    private static bool TryExtractCliOverrides(
        string[] args,
        int startIndex,
        out string? cliConfigPath,
        out string? cliInput,
        out List<string> forwarded,
        out string? error)
    {
        cliConfigPath = null;
        cliInput = null;
        forwarded = [];
        error = null;

        for (int i = startIndex; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--config", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Option '--config' requires a file path value.";
                    return false;
                }

                cliConfigPath = args[++i];
            }
            else if (arg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase))
            {
                cliConfigPath = arg["--config=".Length..];
            }
            else if (arg.Equals("--input", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Option '--input' requires a JSON string value.";
                    return false;
                }

                cliInput = args[++i];
            }
            else if (arg.StartsWith("--input=", StringComparison.OrdinalIgnoreCase))
            {
                cliInput = arg["--input=".Length..];
            }
            else
            {
                forwarded.Add(arg);
            }
        }

        return true;
    }

    private static bool TryReadOption(string[] args, ref int index, string optionName, out string? value)
    {
        string arg = args[index];
        if (arg.Equals(optionName, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 < args.Length)
            {
                value = args[++index];
                return true;
            }

            value = null;
            return true;
        }

        if (arg.StartsWith(optionName + "=", StringComparison.OrdinalIgnoreCase))
        {
            value = arg[(optionName.Length + 1)..];
            return true;
        }

        value = null;
        return false;
    }

    private static bool TryParseManifestTransport(string? value, out DscManifestTransport transport)
    {
        if (string.Equals(value, "both", StringComparison.OrdinalIgnoreCase))
        {
            transport = DscManifestTransport.Both;
            return true;
        }

        if (string.Equals(value, "cli", StringComparison.OrdinalIgnoreCase))
        {
            transport = DscManifestTransport.Cli;
            return true;
        }

        if (string.Equals(value, "jsonrpc", StringComparison.OrdinalIgnoreCase))
        {
            transport = DscManifestTransport.JsonRpc;
            return true;
        }

        transport = DscManifestTransport.Cli;
        return false;
    }

    private static IDscResourceHandler? FindHandler(DscResourceHost host, string filter)
    {
        foreach (IDscResourceHandler handler in host.Resources)
        {
            if (handler.CommandName.Equals(filter, StringComparison.OrdinalIgnoreCase)
                || handler.ResourceType.Equals(filter, StringComparison.OrdinalIgnoreCase))
            {
                return handler;
            }
        }

        return null;
    }

    private static string ResolveCliConfigPath(string? cliConfigPath, string defaultConfigPath)
        => string.IsNullOrWhiteSpace(cliConfigPath)
            ? defaultConfigPath
            : Environment.ExpandEnvironmentVariables(cliConfigPath.Trim());

    private static IReadOnlyList<DscCommandArgument>? PrependCommandArg(string prefix, IReadOnlyList<DscCommandArgument>? args)
        => args is null ? null : [new DscStringCommandArgument(prefix), .. args];

    private static IReadOnlyList<string>? PrependString(string prefix, IReadOnlyList<string>? args)
        => args is null ? null : [prefix, .. args];

    private static bool IsHelpArg(string arg)
        => arg.Equals("--help", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("-h", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("-?", StringComparison.OrdinalIgnoreCase);

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("""
            Usage: wlr dsc <resource> <operation> [--what-if] [--config <path>] [--input <json>]
                   wlr dsc rpc [--config <path>]
                   wlr dsc manifest <list|print|export> [options]

            Resources:
              config            Shmuelie.WinGetLocalRedirector/Config
              settings          Shmuelie.WinGetLocalRedirector/Settings
              package           Shmuelie.WinGetLocalRedirector/Package
              pipeline-source   Shmuelie.WinGetLocalRedirector/PipelineSource
              feed-package      Shmuelie.WinGetLocalRedirector/FeedPackage
              feed-source       Shmuelie.WinGetLocalRedirector/FeedSource
              nuget-package     Shmuelie.WinGetLocalRedirector/NuGetPackage
              nuget-source      Shmuelie.WinGetLocalRedirector/NuGetSource
              github-package    Shmuelie.WinGetLocalRedirector/GitHubPackage
              github-source     Shmuelie.WinGetLocalRedirector/GitHubSource
              startup           Shmuelie.WinGetLocalRedirector/Startup

            Operations:
              get               Retrieve current state as JSON
              test              Test desired state (outputs state + diff JSON lines)
              set [--what-if]   Apply (or simulate) desired state (outputs state + diff JSON lines)
              delete            Remove a multi-instance resource item
              export            Export all instances as JSON lines
              schema            Print JSON Schema (Draft 2020-12) for the resource
              rpc               Start persistent DSC v3 JSON-RPC 2.0 server over stdio
              manifest          List, print, or export *.dsc.resource.json manifests
            """);
    }
}
