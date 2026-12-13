using System.Text.Json;
using System.Text.Json.Nodes;

namespace WingetRedirector.Core.Dsc;

public static class DscCommandRunner
{
    private static readonly Dictionary<string, IDscResourceHandler> Handlers = BuildHandlers();

    public static IReadOnlyCollection<string> ResourceNames => Handlers.Keys;

    public static int Run(
        string[] dscArgs,
        string defaultConfigPath,
        TextReader stdin,
        TextWriter stdout,
        TextWriter stderr,
        bool isStdinRedirected)
    {
        try
        {
            return Execute(dscArgs, defaultConfigPath, stdin, stdout, stderr, isStdinRedirected);
        }
        catch (DscException ex)
        {
            stderr.WriteLine(ex.Message);
            return ex.ExitCode;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Unexpected DSC resource error: {ex.Message}");
            return DscExitCodes.GeneralError;
        }
    }

    private static int Execute(
        string[] dscArgs,
        string defaultConfigPath,
        TextReader stdin,
        TextWriter stdout,
        TextWriter stderr,
        bool isStdinRedirected)
    {
        if (dscArgs.Length == 0
            || dscArgs[0].Equals("--help", StringComparison.OrdinalIgnoreCase)
            || dscArgs[0].Equals("-h", StringComparison.OrdinalIgnoreCase)
            || dscArgs[0].Equals("-?", StringComparison.OrdinalIgnoreCase))
        {
            PrintUsage(stdout);
            return DscExitCodes.Success;
        }

        string resourceName = dscArgs[0];
        if (!Handlers.TryGetValue(resourceName, out IDscResourceHandler? handler))
        {
            throw new DscException(
                DscExitCodes.InvalidInput,
                $"Unknown DSC resource '{resourceName}'. Expected one of: {string.Join(", ", Handlers.Keys)}.");
        }

        if (dscArgs.Length < 2
            || dscArgs[1].Equals("--help", StringComparison.OrdinalIgnoreCase)
            || dscArgs[1].Equals("-h", StringComparison.OrdinalIgnoreCase))
        {
            PrintUsage(stdout);
            return DscExitCodes.Success;
        }

        string operation = dscArgs[1].ToLowerInvariant();
        string? cliConfigPath = null;
        string? cliInput = null;

        for (int i = 2; i < dscArgs.Length; i++)
        {
            string arg = dscArgs[i];
            if (arg.Equals("--config", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= dscArgs.Length)
                {
                    throw new DscException(DscExitCodes.InvalidInput, "Option '--config' requires a file path value.");
                }

                cliConfigPath = dscArgs[++i];
            }
            else if (arg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase))
            {
                cliConfigPath = arg["--config=".Length..];
            }
            else if (arg.Equals("--input", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= dscArgs.Length)
                {
                    throw new DscException(DscExitCodes.InvalidInput, "Option '--input' requires a JSON string value.");
                }

                cliInput = dscArgs[++i];
            }
            else if (arg.StartsWith("--input=", StringComparison.OrdinalIgnoreCase))
            {
                cliInput = arg["--input=".Length..];
            }
            else
            {
                throw new DscException(DscExitCodes.InvalidInput, $"Unrecognized option '{arg}'.");
            }
        }

        if (operation == "schema")
        {
            JsonObject schema = handler.GetSchema();
            stdout.WriteLine(JsonSerializer.Serialize(schema, DscJsonContext.Default.JsonObject));
            return DscExitCodes.Success;
        }

        string? rawInputText = cliInput ?? (isStdinRedirected ? stdin.ReadToEnd() : null);
        JsonObject rawInput = DscJsonHelpers.ParseInputObject(rawInputText);
        (string effectiveConfigPath, bool echoConfigPath) = ResolveConfigPath(rawInput, cliConfigPath, defaultConfigPath);

        switch (operation)
        {
            case "get":
            {
                JsonObject state = handler.Get(effectiveConfigPath, rawInput, echoConfigPath);
                stdout.WriteLine(JsonSerializer.Serialize(state, DscJsonContext.Default.JsonObject));
                return DscExitCodes.Success;
            }
            case "test":
            {
                (JsonObject state, List<string> diff) = handler.Test(effectiveConfigPath, rawInput, echoConfigPath);
                stdout.WriteLine(JsonSerializer.Serialize(state, DscJsonContext.Default.JsonObject));
                stdout.WriteLine(JsonSerializer.Serialize(diff, DscJsonContext.Default.ListString));
                return DscExitCodes.Success;
            }
            case "set":
            {
                (JsonObject state, List<string> diff) = handler.Set(effectiveConfigPath, rawInput, echoConfigPath);
                stdout.WriteLine(JsonSerializer.Serialize(state, DscJsonContext.Default.JsonObject));
                stdout.WriteLine(JsonSerializer.Serialize(diff, DscJsonContext.Default.ListString));
                return DscExitCodes.Success;
            }
            case "delete":
            {
                handler.Delete(effectiveConfigPath, rawInput);
                return DscExitCodes.Success;
            }
            case "export":
            {
                IReadOnlyList<JsonObject> instances = handler.Export(effectiveConfigPath, rawInput, echoConfigPath);
                foreach (JsonObject instance in instances)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(instance, DscJsonContext.Default.JsonObject));
                }

                return DscExitCodes.Success;
            }
            default:
                throw new DscException(
                    DscExitCodes.InvalidInput,
                    $"Unknown DSC operation '{operation}'. Expected one of: get, test, set, delete, export, schema.");
        }
    }

    private static (string ConfigPath, bool EchoConfigPath) ResolveConfigPath(
        JsonObject rawInput,
        string? cliConfigPath,
        string defaultConfigPath)
    {
        foreach (KeyValuePair<string, JsonNode?> kvp in rawInput)
        {
            if (kvp.Key.Equals("ConfigPath", StringComparison.OrdinalIgnoreCase))
            {
                if (kvp.Value is null)
                {
                    break;
                }

                if (kvp.Value is JsonValue val && val.TryGetValue(out string? path) && !string.IsNullOrWhiteSpace(path))
                {
                    return (Environment.ExpandEnvironmentVariables(path.Trim()), true);
                }

                throw new DscException(DscExitCodes.InvalidInput, "Property 'ConfigPath' must be a non-empty string.");
            }
        }

        if (!string.IsNullOrWhiteSpace(cliConfigPath))
        {
            return (Environment.ExpandEnvironmentVariables(cliConfigPath.Trim()), false);
        }

        return (defaultConfigPath, false);
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("""
            Usage: wlr dsc <resource> <operation> [--config <path>] [--input <json>]

            Resources:
              config            Shmuelie.WinGetLocalRedirector/Config
              settings          Shmuelie.WinGetLocalRedirector/Settings
              package           Shmuelie.WinGetLocalRedirector/Package
              pipeline-source   Shmuelie.WinGetLocalRedirector/PipelineSource
              feed-package      Shmuelie.WinGetLocalRedirector/FeedPackage
              feed-source       Shmuelie.WinGetLocalRedirector/FeedSource
              github-package    Shmuelie.WinGetLocalRedirector/GitHubPackage
              github-source     Shmuelie.WinGetLocalRedirector/GitHubSource

            Operations:
              get               Retrieve current state as JSON
              test              Test desired state (outputs state + diff JSON lines)
              set               Apply desired state (outputs state + diff JSON lines)
              delete            Remove a multi-instance resource item
              export            Export all instances as JSON lines
              schema            Print JSON Schema (Draft 2020-12) for the resource
            """);
    }

    private static Dictionary<string, IDscResourceHandler> BuildHandlers()
    {
        IDscResourceHandler[] all =
        [
            new ConfigDscHandler(),
            new SettingsDscHandler(),
            new PackageDscHandler(),
            new PipelineSourceDscHandler(),
            new FeedPackageDscHandler(),
            new FeedSourceDscHandler(),
            new GitHubPackageDscHandler(),
            new GitHubSourceDscHandler(),
        ];

        var map = new Dictionary<string, IDscResourceHandler>(StringComparer.OrdinalIgnoreCase);
        foreach (IDscResourceHandler h in all)
        {
            map[h.CliName] = h;
        }

        return map;
    }
}
