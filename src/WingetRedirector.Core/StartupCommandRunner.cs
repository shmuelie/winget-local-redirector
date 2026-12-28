using System.Text.Json;

namespace WingetRedirector.Core;

public static class StartupCommandRunner
{
    public static int Run(
        string[] startupArgs,
        TextWriter stdout,
        TextWriter stderr,
        IStartupTaskService? startupTaskService = null)
        => RunAsync(startupArgs, stdout, stderr, startupTaskService)
            .GetAwaiter()
            .GetResult();

    public static async Task<int> RunAsync(
        string[] startupArgs,
        TextWriter stdout,
        TextWriter stderr,
        IStartupTaskService? startupTaskService = null,
        CancellationToken cancellationToken = default)
    {
        if (startupArgs.Length == 0
            || startupArgs[0].Equals("--help", StringComparison.OrdinalIgnoreCase)
            || startupArgs[0].Equals("-h", StringComparison.OrdinalIgnoreCase)
            || startupArgs[0].Equals("-?", StringComparison.OrdinalIgnoreCase))
        {
            PrintUsage(stdout);
            return 0;
        }

        string action = startupArgs[0].ToLowerInvariant();
        if (action is not ("status" or "enable" or "disable"))
        {
            stderr.WriteLine($"Unknown startup subcommand '{startupArgs[0]}'. Expected: status, enable, disable.");
            return 2;
        }

        bool outputJson = false;
        for (int i = 1; i < startupArgs.Length; i++)
        {
            string arg = startupArgs[i];
            if (arg.Equals("--help", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("-h", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("-?", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage(stdout);
                return 0;
            }

            if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase))
            {
                outputJson = true;
            }
            else
            {
                stderr.WriteLine($"Unrecognized option '{arg}'.");
                return 2;
            }
        }

        IStartupTaskService service = startupTaskService ?? new WindowsStartupTaskService();

        try
        {
            switch (action)
            {
                case "status":
                {
                    AppStartupState state = await service.GetStateAsync(cancellationToken).ConfigureAwait(false);
                    string message = WindowsStartupTaskService.FormatMessage(state);
                    WriteOutput(stdout, outputJson, new StartupTaskStatusOutput(
                        TaskId: service.TaskId,
                        State: state,
                        Enabled: state.IsEnabled(),
                        Available: state != AppStartupState.Unpackaged,
                        Message: message));
                    return 0;
                }

                case "enable":
                {
                    AppStartupState state = await service.EnableAsync(cancellationToken).ConfigureAwait(false);
                    bool succeeded = state.IsEnabled();
                    string message = WindowsStartupTaskService.FormatMessage(state, desiredEnabled: true);
                    var payload = new StartupTaskStatusOutput(
                        TaskId: service.TaskId,
                        State: state,
                        Enabled: succeeded,
                        Available: state != AppStartupState.Unpackaged,
                        Message: message);

                    if (outputJson)
                    {
                        WriteOutput(stdout, true, payload);
                    }
                    else if (succeeded)
                    {
                        stdout.WriteLine(message);
                    }
                    else
                    {
                        stderr.WriteLine(message);
                    }

                    return succeeded ? 0 : 1;
                }

                case "disable":
                {
                    AppStartupState state = await service.DisableAsync(cancellationToken).ConfigureAwait(false);
                    bool succeeded = state is AppStartupState.Disabled or AppStartupState.DisabledByUser or AppStartupState.DisabledByPolicy;
                    string message = WindowsStartupTaskService.FormatMessage(state, desiredEnabled: false);
                    var payload = new StartupTaskStatusOutput(
                        TaskId: service.TaskId,
                        State: state,
                        Enabled: state.IsEnabled(),
                        Available: state != AppStartupState.Unpackaged,
                        Message: message);

                    if (outputJson)
                    {
                        WriteOutput(stdout, true, payload);
                    }
                    else if (succeeded)
                    {
                        stdout.WriteLine(message);
                    }
                    else
                    {
                        stderr.WriteLine(message);
                    }

                    return succeeded ? 0 : 1;
                }

                default:
                    return 2;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stderr.WriteLine($"Startup task operation failed: {ex.Message}");
            return 1;
        }
    }

    private static void WriteOutput(TextWriter output, bool asJson, StartupTaskStatusOutput status)
    {
        if (asJson)
        {
            output.WriteLine(JsonSerializer.Serialize(status, DscJsonContext.Default.StartupTaskStatusOutput));
        }
        else
        {
            output.WriteLine($"{status.State}: {status.Message}");
        }
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("""
            Usage: wlr startup <status|enable|disable> [options]

            Subcommands:
              status            Show the current MSIX StartupTask state for auto-start with Windows
              enable            Request enabling auto-start with Windows
              disable           Disable auto-start with Windows

            Options:
              --json            Emit result as JSON
            """);
    }
}
