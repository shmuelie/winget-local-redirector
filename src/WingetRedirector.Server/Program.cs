using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;
using WingetRedirector.Core;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Dsc;

namespace WingetRedirector.Server;

public static partial class Program
{
    private const string TrayMutexName = @"Local\WingetLocalRedirector.Tray";
    private const string StartupEventArg = "--startup-event";
    private static readonly nint DpiAwarenessContextPerMonitorAwareV2 = new(-4);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessDpiAwarenessContext(nint value);

    public static string DefaultUserConfigPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "winget-local-redirector",
        "appsettings.json");

    public static string DefaultLogFilePath { get; } = ResolveDefaultLogFilePath(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        WindowsStartupTaskService.TryGetCurrentPackageFamilyName());

    internal static string ResolveDefaultLogFilePath(string localAppDataPath, string? packageFamilyName)
    {
        if (!string.IsNullOrWhiteSpace(packageFamilyName))
        {
            return Path.Combine(
                localAppDataPath,
                "Packages",
                packageFamilyName.Trim(),
                "LocalCache",
                "Local",
                "winget-local-redirector",
                "logs",
                "redirector.log");
        }

        return Path.Combine(
            localAppDataPath,
            "winget-local-redirector",
            "logs",
            "redirector.log");
    }

    public static string AppVersion { get; } = typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion
        ?? typeof(Program).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    [STAThread]
    public static int Main(string[] args)
    {
        _ = SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);

        if (args.Length > 0 && args[0].Equals("dsc", StringComparison.OrdinalIgnoreCase))
        {
            return DscCommandRunner.Run(
                args[1..],
                DefaultUserConfigPath,
                Console.In,
                Console.Out,
                Console.Error,
                Console.IsInputRedirected,
                version: AppVersion);
        }

        if (args.Length > 0 && args[0].Equals("source", StringComparison.OrdinalIgnoreCase))
        {
            return SourceCommandRunner.Run(
                args[1..],
                DefaultUserConfigPath,
                Console.Out,
                Console.Error);
        }

        if (args.Length > 0 && args[0].Equals("startup", StringComparison.OrdinalIgnoreCase))
        {
            return StartupCommandRunner.Run(
                args[1..],
                Console.Out,
                Console.Error);
        }

        if (HasFlag(args, "--version"))
        {
            Console.WriteLine(AppVersion);
            return 0;
        }

        if (HasFlag(args, "--schema"))
        {
            Console.Write(AppSettingsSchemaGenerator.GenerateIndentedJson());
            return 0;
        }

        if (HasFlag(args, "--help") || HasFlag(args, "-h") || HasFlag(args, "-?"))
        {
            PrintHelp();
            return 0;
        }

        bool consoleMode = HasFlag(args, "--console") || HasFlag(args, "--headless");
        bool trayWorkerMode = HasFlag(args, "--tray");
        bool noDetach = HasFlag(args, "--no-detach") || HasFlag(args, "--foreground");
        string? startupEventName = ExtractOptionValue(args, StartupEventArg);

        string[] filteredArgs = FilterHostArgs(args);

        if (consoleMode)
        {
            return RunConsoleMode(filteredArgs, new HttpsCertificateManager(), Console.Error);
        }

        if (!trayWorkerMode && !noDetach)
        {
            return LaunchDetachedTrayFromConsole(filteredArgs);
        }

        if (trayWorkerMode)
        {
            Console.SetIn(TextReader.Null);
            Console.SetOut(TextWriter.Null);
            Console.SetError(TextWriter.Null);
        }

        using var singleInstanceMutex = new Mutex(initiallyOwned: true, TrayMutexName, out bool createdNew);
        if (!createdNew)
        {
            if (!string.IsNullOrWhiteSpace(startupEventName))
            {
                SignalStartupEvent(startupEventName);
                return 0;
            }

            Win32Dialogs.ShowInfo(
                "WinGet Local Redirector is already running in the system tray.",
                "WinGet Local Redirector");
            return 0;
        }

        var windowProvider = new TrayParentWindowProvider();
        var trayCertManager = new HttpsCertificateManager();
        WebApplication? trayApp = null;
        TrayApplicationContext? context = null;
        bool initialServerRunning = false;
        try
        {
            trayApp = BuildWebApplicationInternal(
                filteredArgs,
                useTrayParentWindow: true,
                configureBuilder: null,
                suppressConsoleLogging: trayWorkerMode,
                sharedWindowProvider: windowProvider,
                certificateManager: trayCertManager);

            HttpsCertificateCheckResult certCheck = InspectEffectiveCertificate(trayApp, trayCertManager);
            StartupErrorInfo? initialStartupError = null;
            if (certCheck.Status is HttpsCertificateStatus.Trusted or HttpsCertificateStatus.CustomConfigured)
            {
                try
                {
                    trayApp.StartAsync().GetAwaiter().GetResult();
                    initialServerRunning = true;
                }
                catch (Exception ex)
                {
                    int port = ResolveConfiguredPort(trayApp);
                    initialStartupError = ServerStartupDiagnostics.Classify(ex, port);
                    trayApp.Logger.LogError(
                        ex,
                        "Starting tray host in degraded mode because Kestrel failed to start on port {Port}: {Details}",
                        port,
                        initialStartupError.DetailedMessage);
                }
            }
            else
            {
                string guidance = HttpsCertificateManager.FormatActionableGuidance(certCheck);
                if (certCheck.Status is HttpsCertificateStatus.CustomInvalid or HttpsCertificateStatus.CustomUntrusted)
                {
                    initialStartupError = new StartupErrorInfo(
                        ShortStatus: certCheck.Status == HttpsCertificateStatus.CustomUntrusted
                            ? "Custom HTTPS cert untrusted"
                            : "Custom HTTPS cert invalid",
                        DetailedMessage: guidance,
                        IsPortBindFailure: false);
                }

                trayApp.Logger.LogWarning(
                    "Starting tray host in degraded mode ({Status}): {Guidance}",
                    certCheck.Status,
                    guidance);
            }

            context = new TrayApplicationContext(
                trayApp,
                windowProvider,
                DefaultUserConfigPath,
                DefaultLogFilePath,
                initialServerRunning: initialServerRunning,
                initialCertificateStatus: certCheck.Status,
                startServerAsync: async ct =>
                {
                    WebApplication startedApp = BuildWebApplicationInternal(
                        filteredArgs,
                        useTrayParentWindow: true,
                        configureBuilder: null,
                        suppressConsoleLogging: trayWorkerMode,
                        sharedWindowProvider: windowProvider,
                        certificateManager: trayCertManager);
                    try
                    {
                        HttpsCertificateCheckResult retryCheck = InspectEffectiveCertificate(startedApp, trayCertManager);
                        if (retryCheck.Status is not (HttpsCertificateStatus.Trusted or HttpsCertificateStatus.CustomConfigured))
                        {
                            throw new InvalidOperationException(HttpsCertificateManager.FormatActionableGuidance(retryCheck));
                        }

                        await startedApp.StartAsync(ct).ConfigureAwait(false);
                        return startedApp;
                    }
                    catch
                    {
                        await startedApp.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                },
                certificateManager: trayCertManager,
                initialStartupError: initialStartupError);

            SignalStartupEvent(startupEventName);
            context.RunMessageLoop();
            return 0;
        }
        catch (Exception ex)
        {
            TryWriteStartupError(ex);
            SignalStartupEvent(startupEventName);
            if (string.IsNullOrWhiteSpace(startupEventName))
            {
                Win32Dialogs.ShowError(
                    $"WinGet Local Redirector failed to start:\n\n{ex.Message}\n\nSee log: {DefaultLogFilePath}",
                    "WinGet Local Redirector");
            }
            return 1;
        }
        finally
        {
            WebApplication? activeApp = context?.CurrentApp ?? trayApp;
            bool wasRunning = context?.IsServerRunning ?? initialServerRunning;
            context?.Dispose();
            ShutdownTrayHost(activeApp, wasRunning);
        }
    }

    internal static string[] FilterHostArgs(string[] args)
    {
        List<string> result = [];
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--console", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--headless", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--tray", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--no-detach", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--foreground", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--startup", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("/Startup", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("-Embedding", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("-ServerName:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (arg.Equals(StartupEventArg, StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            if (arg.StartsWith(StartupEventArg + "=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(arg);
        }

        return [.. result];
    }

    private static int LaunchDetachedTrayFromConsole(string[] filteredArgs)
    {
        if (Mutex.TryOpenExisting(TrayMutexName, out Mutex? existing))
        {
            existing.Dispose();
            Console.WriteLine("WinGet Local Redirector is already running in the system tray.");
            return 0;
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            Console.Error.WriteLine("Unable to determine executable path for detached tray launch.");
            return 1;
        }

        string startupEventName = $"Local\\WingetLocalRedirector.Ready.{Guid.NewGuid():N}";
        using var readyEvent = new EventWaitHandle(initialState: false, EventResetMode.ManualReset, startupEventName);

        string[] childArgs = [.. BuildDetachedTrayArguments(startupEventName, filteredArgs)];
        using DetachedProcess child = DetachedProcessLauncher.StartNoWindow(exePath, childArgs);

        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (!readyEvent.WaitOne(100))
        {
            if (child.HasExited(out int exitCode))
            {
                Console.Error.WriteLine($"WinGet Local Redirector failed to start (exit code {exitCode}). See log: {DefaultLogFilePath}");
                return exitCode == 0 ? 1 : exitCode;
            }

            if (DateTime.UtcNow >= deadline)
            {
                Console.Error.WriteLine($"Timed out waiting for tray host startup. See log: {DefaultLogFilePath}");
                return 1;
            }
        }

        if (child.HasExited(out int postExitCode) && postExitCode != 0)
        {
            Console.Error.WriteLine($"WinGet Local Redirector failed to start (exit code {postExitCode}). See log: {DefaultLogFilePath}");
            return postExitCode;
        }

        Console.WriteLine($"WinGet Local Redirector started in the system tray (PID {child.ProcessId}).");
        return 0;
    }

    internal static void ShutdownTrayHost(WebApplication? trayApp, bool stopServer = true)
    {
        if (trayApp is null)
        {
            return;
        }

        // Clear SynchronizationContext before async teardown so StopAsync/DisposeAsync cannot deadlock on the exited UI loop.
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            Task.Run(async () =>
            {
                if (stopServer)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await trayApp.StopAsync(cts.Token).ConfigureAwait(false);
                }
                await trayApp.DisposeAsync().ConfigureAwait(false);
            }).Wait(TimeSpan.FromSeconds(7));
        }
        catch (Exception ex)
        {
            TryWriteStartupError(ex);
        }
    }

    private static void SignalStartupEvent(string? eventName)
    {
        if (string.IsNullOrWhiteSpace(eventName))
        {
            return;
        }

        try
        {
            if (EventWaitHandle.TryOpenExisting(eventName, out EventWaitHandle? handle))
            {
                using (handle)
                {
                    handle.Set();
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
        }
    }

    internal static IReadOnlyList<string> BuildDetachedTrayArguments(string startupEventName, string[] filteredArgs)
    {
        List<string> result = ["--tray", StartupEventArg, startupEventName];
        result.AddRange(filteredArgs);
        return result;
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"""
            WinGet Local Redirector v{AppVersion}
            Usage: WingetRedirector.Server.exe [options]
                   WingetRedirector.Server.exe source <add|remove|status> [options]
                   WingetRedirector.Server.exe startup <status|enable|disable> [options]
                   WingetRedirector.Server.exe dsc <resource> <operation> [--config <path>] [--input <json>]

            Options:
              (default)               Start in the Windows system tray (detaches when launched from a terminal)
              --console, --headless   Run in the foreground console with live logging
              --no-detach             Keep tray process attached to the current session
              --version               Print application version and exit
              --schema                Print JSON Schema for appsettings.json and exit
              --help, -h, -?          Show this help message
              --urls <URLS>           Override loopback HTTPS listen URL(s)

            WinGet Source Management:
              source <add|remove|status>  Register, unregister, or inspect the local WinGet REST source

            Windows Auto-Start (MSIX):
              startup <status|enable|disable>  Inspect or toggle Windows auto-start for MSIX installs

            DSC v3 Resources:
              dsc <resource> <op>     Manage settings via DSC v3 (config, settings, package,
                                      pipeline-source, feed-package, feed-source, nuget-package,
                                      nuget-source, github-package, github-source, startup);
                                      supports --what-if, --config, --input
              dsc rpc                 Start persistent DSC v3 JSON-RPC 2.0 server over stdio
              dsc manifest <cmd>      List, print, or export *.dsc.resource.json manifests
            """);
    }

    private static bool HasFlag(string[] args, string flag)
        => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

    private static string? ExtractOptionValue(string[] args, string optionName)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith(optionName + "=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i][(optionName.Length + 1)..];
            }
            if (args[i].Equals(optionName, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }
        }

        return null;
    }

    public static WebApplication BuildWebApplication(
        string[] args,
        bool useTrayParentWindow = false,
        Action<WebApplicationBuilder>? configureBuilder = null,
        bool suppressConsoleLogging = false)
        => BuildWebApplicationInternal(
            args,
            useTrayParentWindow,
            configureBuilder,
            suppressConsoleLogging,
            sharedWindowProvider: null,
            certificateManager: null);

    internal static int RunConsoleMode(
        string[] filteredArgs,
        HttpsCertificateManager certManager,
        TextWriter errorWriter,
        string? userConfigPath = null,
        string? logFilePath = null,
        Action<WebApplication>? runApp = null)
    {
        WebApplication? consoleApp = null;
        try
        {
            consoleApp = BuildWebApplicationInternal(
                filteredArgs,
                useTrayParentWindow: false,
                configureBuilder: null,
                suppressConsoleLogging: false,
                sharedWindowProvider: null,
                certificateManager: certManager,
                userConfigPath: userConfigPath,
                logFilePath: logFilePath);

            HttpsCertificateCheckResult certCheck = InspectEffectiveCertificate(consoleApp, certManager);
            if (certCheck.Status is HttpsCertificateStatus.Missing or HttpsCertificateStatus.CustomInvalid)
            {
                string guidance = HttpsCertificateManager.FormatActionableGuidance(certCheck);
                TryWriteStartupError(new InvalidOperationException(guidance), logFilePath: logFilePath);
                errorWriter.WriteLine($"WinGet Local Redirector cannot start: {guidance}");
                return 1;
            }

            if (certCheck.Status is HttpsCertificateStatus.PresentButUntrusted or HttpsCertificateStatus.CustomUntrusted)
            {
                string guidance = HttpsCertificateManager.FormatActionableGuidance(certCheck);
                consoleApp.Logger.LogWarning("{Guidance}", guidance);
                errorWriter.WriteLine($"Warning: {guidance}");
            }

            if (runApp is not null)
            {
                runApp(consoleApp);
            }
            else
            {
                consoleApp.Run();
            }

            return 0;
        }
        catch (Exception ex)
        {
            int port = consoleApp is not null ? ResolveConfiguredPort(consoleApp) : RedirectorOptions.DefaultPort;
            StartupErrorInfo errorInfo = ServerStartupDiagnostics.Classify(ex, port);
            consoleApp?.Logger.LogCritical(ex, "WinGet Local Redirector failed to start: {Details}", errorInfo.DetailedMessage);
            TryWriteStartupError(ex, errorInfo.DetailedMessage, logFilePath);
            errorWriter.WriteLine($"WinGet Local Redirector failed to start: {errorInfo.DetailedMessage}");
            return 1;
        }
        finally
        {
            if (consoleApp is not null)
            {
                consoleApp.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
    }

    internal static WebApplication BuildWebApplicationInternal(
        string[] args,
        bool useTrayParentWindow,
        Action<WebApplicationBuilder>? configureBuilder,
        bool suppressConsoleLogging,
        TrayParentWindowProvider? sharedWindowProvider,
        HttpsCertificateManager? certificateManager,
        string? userConfigPath = null,
        string? logFilePath = null)
    {
        string effectiveUserConfigPath = string.IsNullOrWhiteSpace(userConfigPath)
            ? DefaultUserConfigPath
            : userConfigPath;
        string effectiveLogFilePath = string.IsNullOrWhiteSpace(logFilePath)
            ? DefaultLogFilePath
            : logFilePath;

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });

        PolicyEnforcementPostConfigureOptions? policyPostConfigure = null;
        EffectivePolicyStatus initialPolicyStatus = EffectivePolicyStatus.None;
        HttpsCertificateConfig? effectiveHttpsCertConfig = null;
        IConfiguration? effectiveKestrelConfig = null;
        if (configureBuilder is null)
        {
            builder.Configuration.AddJsonFile(effectiveUserConfigPath, optional: true, reloadOnChange: true);

            string? policyMachineJsonPath = PolicyConfigurationResolver.ResolvePolicyMachineJsonPath();
            if (!string.IsNullOrWhiteSpace(policyMachineJsonPath))
            {
                // Attach with reloadOnChange so IOptionsMonitor<RedirectorOptions> triggers PostConfigure on edits.
                builder.Configuration.AddJsonFile(policyMachineJsonPath, optional: true, reloadOnChange: true);
            }

            string bundledConfigPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            policyPostConfigure = new PolicyEnforcementPostConfigureOptions(
                bundledConfigPath: bundledConfigPath,
                userConfigPath: effectiveUserConfigPath,
                machineConfigPath: PolicyConfigurationResolver.DefaultMachineConfigPath);

            // Eagerly evaluate policy layers (fail-closed on malformed/missing PolicyConfigPath) so Kestrel port and startup logs see enforced policy.
            RedirectorOptions startupProbe = new();
            builder.Configuration.GetSection(RedirectorOptions.SectionName).Bind(startupProbe);
            policyPostConfigure.PostConfigure(null, startupProbe);
            initialPolicyStatus = policyPostConfigure.LatestPolicyStatus;
            effectiveHttpsCertConfig = startupProbe.HttpsCertificate?.Clone();

            // When MDM locks AllowUserConfig=false, do not honor user-file Kestrel:Certificates:Default or Kestrel:Endpoints;
            // only allow machine-managed policy JSON Kestrel settings (if present).
            effectiveKestrelConfig = BuildEffectiveKestrelConfiguration(
                builder.Configuration,
                initialPolicyStatus.AllowUserConfig,
                policyMachineJsonPath);

            builder.Services.AddSingleton<IPostConfigureOptions<RedirectorOptions>>(policyPostConfigure);
            builder.Services.AddSingleton(policyPostConfigure);
        }
        else
        {
            builder.WebHost.UseKestrelHttpsConfiguration();
        }

        if (suppressConsoleLogging)
        {
            builder.Logging.ClearProviders();
        }

        builder.Logging.AddProvider(new SimpleFileLoggerProvider(effectiveLogFilePath));

        builder.Services
            .AddOptions<RedirectorOptions>()
            .BindConfiguration(RedirectorOptions.SectionName)
            .ValidateOnStart();

        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = null;
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, WinGetJsonContext.Default);
        });

        if (sharedWindowProvider is not null)
        {
            builder.Services.AddSingleton<IParentWindowProvider>(sharedWindowProvider);
        }
        else if (useTrayParentWindow)
        {
            builder.Services.AddSingleton<IParentWindowProvider, TrayParentWindowProvider>();
        }

        builder.Services.AddWingetRedirectorCore();

        configureBuilder?.Invoke(builder);

        if (configureBuilder is null)
        {
            IConfiguration kestrelConfig = effectiveKestrelConfig ?? builder.Configuration;
            ValidateKestrelEndpointsConfig(kestrelConfig);

            bool portEnforcedByPolicy = initialPolicyStatus.EnforcedPort.HasValue || !initialPolicyStatus.AllowUserConfig;
            bool hasExplicitKestrelEndpoints = !portEnforcedByPolicy
                && kestrelConfig.GetSection("Kestrel:Endpoints").GetChildren().Any();
            string? effectiveUrls = portEnforcedByPolicy
                ? null
                : builder.WebHost.GetSetting(WebHostDefaults.ServerUrlsKey)
                    ?? builder.Configuration[WebHostDefaults.ServerUrlsKey];
            if (!string.IsNullOrWhiteSpace(effectiveUrls))
            {
                ValidateLoopbackHttpsUrls(effectiveUrls);
            }

            HttpsCertificateManager certMgr = certificateManager ?? new HttpsCertificateManager();
            X509Certificate2? resolvedCert = certMgr.ResolveServerCertificate(
                kestrelConfig,
                effectiveHttpsCertConfig,
                allowKestrelConfig: true,
                out HttpsCertificateCheckResult certResult);

            // Only configure Kestrel HTTPS when a certificate resolved; otherwise Build() eagerly
            // invokes KestrelServerOptions setup and throws before tray degraded mode or console guidance can run.
            if (resolvedCert is not null)
            {
                builder.WebHost.UseKestrelHttpsConfiguration();

                if (string.IsNullOrWhiteSpace(effectiveUrls) && !hasExplicitKestrelEndpoints)
                {
                    int port = initialPolicyStatus.EnforcedPort
                        ?? (initialPolicyStatus.AllowUserConfig
                            ? builder.Configuration.GetValue<int?>($"{RedirectorOptions.SectionName}:Port") ?? RedirectorOptions.DefaultPort
                            : RedirectorOptions.DefaultPort);
                    builder.WebHost.ConfigureKestrel(kestrel =>
                    {
                        kestrel.Listen(IPAddress.Loopback, port, listen => listen.UseHttps(resolvedCert));
                        kestrel.Listen(IPAddress.IPv6Loopback, port, listen => listen.UseHttps(resolvedCert));
                    });
                }
                else if (effectiveHttpsCertConfig is { HasAnySetting: true }
                    || !string.IsNullOrWhiteSpace(effectiveUrls))
                {
                    builder.WebHost.ConfigureKestrel(kestrel =>
                    {
                        kestrel.ConfigureHttpsDefaults(https => https.ServerCertificate = resolvedCert);
                    });
                }
                else
                {
                    resolvedCert.Dispose();
                }
            }

            builder.Services.AddSingleton(certResult);
        }

        WebApplication app = builder.Build();
        if (configureBuilder is null)
        {
            if (initialPolicyStatus.IsPolicyActive)
            {
                app.Logger.LogInformation(
                    "Enterprise MDM/Group Policy active (layers: {Layers}; AllowUserConfig={AllowUserConfig}, AllowUserSources={AllowUserSources}).",
                    string.Join(", ", initialPolicyStatus.ActiveLayers),
                    initialPolicyStatus.AllowUserConfig,
                    initialPolicyStatus.AllowUserSources);
            }

            app.Lifetime.ApplicationStarted.Register(() =>
            {
                IServerAddressesFeature? addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
                if (addresses is not null && addresses.Addresses.Count > 0)
                {
                    try
                    {
                        ValidateLoopbackHttpsUrls(string.Join(';', addresses.Addresses));
                    }
                    catch (Exception ex)
                    {
                        app.Logger.LogCritical(ex, "Stopping server due to non-loopback or insecure listener configuration.");
                        app.Lifetime.StopApplication();
                    }
                }
            });
        }

        app.MapWinGetSourceEndpoints();
        return app;
    }

    internal static void ValidateKestrelEndpointsConfig(IConfiguration configuration)
    {
        foreach (IConfigurationSection endpoint in configuration.GetSection("Kestrel:Endpoints").GetChildren())
        {
            string? url = endpoint["Url"];
            if (string.IsNullOrWhiteSpace(url))
            {
                throw new InvalidOperationException($"Kestrel:Endpoints:{endpoint.Key} must specify a loopback HTTPS Url.");
            }
            ValidateLoopbackHttpsUrls(url);
        }
    }

    internal static void ValidateLoopbackHttpsUrls(string urlsValue)
    {
        foreach (string rawUrl in urlsValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri))
            {
                throw new InvalidOperationException($"Invalid server URL '{rawUrl}'. Only loopback HTTPS URLs are permitted.");
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Insecure server URL '{rawUrl}' is rejected. Only HTTPS loopback URLs are permitted.");
            }

            bool isLoopback = string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                || (IPAddress.TryParse(uri.Host, out IPAddress? ip) && IPAddress.IsLoopback(ip));

            if (!isLoopback)
            {
                throw new InvalidOperationException($"Non-loopback server URL '{rawUrl}' is rejected. Binding is restricted to loopback addresses.");
            }
        }
    }

    internal static IConfiguration BuildEffectiveKestrelConfiguration(
        IConfiguration mergedConfiguration,
        bool allowUserConfig,
        string? machinePolicyJsonPath)
    {
        if (allowUserConfig)
        {
            return mergedConfiguration;
        }

        ConfigurationBuilder policyOnly = new();
        if (!string.IsNullOrWhiteSpace(machinePolicyJsonPath) && File.Exists(machinePolicyJsonPath))
        {
            policyOnly.AddJsonFile(machinePolicyJsonPath, optional: true, reloadOnChange: false);
        }

        return policyOnly.Build();
    }

    internal static HttpsCertificateCheckResult InspectEffectiveCertificate(
        WebApplication app,
        HttpsCertificateManager certificateManager)
    {
        HttpsCertificateCheckResult? startupCheck = app.Services.GetService<HttpsCertificateCheckResult>();
        if (startupCheck is not null)
        {
            return startupCheck;
        }

        RedirectorOptions opts = app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        EffectivePolicyStatus policyStatus = app.Services.GetService<PolicyEnforcementPostConfigureOptions>()?.LatestPolicyStatus
            ?? EffectivePolicyStatus.None;
        IConfiguration kestrelConfig = BuildEffectiveKestrelConfiguration(
            app.Configuration,
            policyStatus.AllowUserConfig,
            policyStatus.EffectivePolicyConfigPath);
        return certificateManager.Inspect(kestrelConfig, opts.HttpsCertificate, allowKestrelConfig: true);
    }

    internal static int ResolveConfiguredPort(WebApplication app)
    {
        try
        {
            return app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue.Port;
        }
        catch
        {
            return app.Configuration.GetValue<int?>($"{RedirectorOptions.SectionName}:Port") ?? RedirectorOptions.DefaultPort;
        }
    }

    private static void TryWriteStartupError(Exception ex, string? detail = null, string? logFilePath = null)
    {
        string targetLogPath = string.IsNullOrWhiteSpace(logFilePath) ? DefaultLogFilePath : logFilePath;
        try
        {
            string? dir = Path.GetDirectoryName(targetLogPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string summary = string.IsNullOrWhiteSpace(detail) ? string.Empty : $"{detail}{Environment.NewLine}";
            File.AppendAllText(targetLogPath, $"{DateTimeOffset.UtcNow:O} [Critical] Startup failed: {summary}{ex}{Environment.NewLine}");
        }
        catch (Exception logEx) when (logEx is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Failed to write startup log '{targetLogPath}': {logEx.Message}");
            System.Diagnostics.Debug.WriteLine($"Failed to write startup log '{targetLogPath}': {logEx}");
        }
    }
}
