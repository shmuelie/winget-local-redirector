using System.Net;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;
using WingetRedirector.Core;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Server;

public static class Program
{
    public static string DefaultUserConfigPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "winget-local-redirector",
        "appsettings.json");

    public static string DefaultLogFilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "winget-local-redirector",
        "logs",
        "redirector.log");

    public static string AppVersion { get; } = typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion
        ?? typeof(Program).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--version", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine(AppVersion);
            return 0;
        }

        bool consoleMode = args.Contains("--console", StringComparer.OrdinalIgnoreCase)
            || args.Contains("--headless", StringComparer.OrdinalIgnoreCase);

        string[] filteredArgs = args
            .Where(a => !a.Equals("--console", StringComparison.OrdinalIgnoreCase)
                && !a.Equals("--headless", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (consoleMode)
        {
            try
            {
                WebApplication app = BuildWebApplication(filteredArgs, useTrayParentWindow: false);
                app.Run();
                return 0;
            }
            catch (Exception ex)
            {
                TryWriteStartupError(ex);
                Console.Error.WriteLine($"WinGet Local Redirector failed to start: {ex.Message}");
                return 1;
            }
        }

        ApplicationConfiguration.Initialize();
        using var singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\WingetLocalRedirector.Tray", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "WinGet Local Redirector is already running in the system tray.",
                "WinGet Local Redirector",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return 0;
        }

        try
        {
            WebApplication trayApp = BuildWebApplication(filteredArgs, useTrayParentWindow: true);
            TrayParentWindowProvider windowProvider = (TrayParentWindowProvider)trayApp.Services.GetRequiredService<IParentWindowProvider>();

            trayApp.StartAsync().GetAwaiter().GetResult();
            using var context = new TrayApplicationContext(trayApp, windowProvider, DefaultUserConfigPath, DefaultLogFilePath);
            Application.Run(context);
            return 0;
        }
        catch (Exception ex)
        {
            TryWriteStartupError(ex);
            MessageBox.Show(
                $"WinGet Local Redirector failed to start:\n\n{ex.Message}\n\nSee log: {DefaultLogFilePath}",
                "WinGet Local Redirector",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 1;
        }
    }

    public static WebApplication BuildWebApplication(
        string[] args,
        bool useTrayParentWindow = false,
        Action<WebApplicationBuilder>? configureBuilder = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        builder.Configuration.AddJsonFile(DefaultUserConfigPath, optional: true, reloadOnChange: true);

        builder.Logging.AddProvider(new SimpleFileLoggerProvider(DefaultLogFilePath));

        builder.Services
            .AddOptions<RedirectorOptions>()
            .BindConfiguration(RedirectorOptions.SectionName)
            .ValidateOnStart();

        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = null;
        });

        if (useTrayParentWindow)
        {
            builder.Services.AddSingleton<IParentWindowProvider, TrayParentWindowProvider>();
        }

        builder.Services.AddWingetRedirectorCore();

        configureBuilder?.Invoke(builder);

        if (configureBuilder is null)
        {
            ValidateKestrelEndpointsConfig(builder.Configuration);

            string? effectiveUrls = builder.WebHost.GetSetting(WebHostDefaults.ServerUrlsKey)
                ?? builder.Configuration[WebHostDefaults.ServerUrlsKey];
            if (!string.IsNullOrWhiteSpace(effectiveUrls))
            {
                ValidateLoopbackHttpsUrls(effectiveUrls);
            }
            else if (!builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
            {
                int port = builder.Configuration.GetValue<int?>($"{RedirectorOptions.SectionName}:Port") ?? 50443;
                X509Certificate2? devCert = FindAspNetDevCertificate();
                builder.WebHost.ConfigureKestrel(kestrel =>
                {
                    kestrel.Listen(IPAddress.Loopback, port, listen =>
                    {
                        if (devCert is not null)
                        {
                            listen.UseHttps(devCert);
                        }
                        else
                        {
                            listen.UseHttps();
                        }
                    });
                    kestrel.Listen(IPAddress.IPv6Loopback, port, listen =>
                    {
                        if (devCert is not null)
                        {
                            listen.UseHttps(devCert);
                        }
                        else
                        {
                            listen.UseHttps();
                        }
                    });
                });
            }
        }

        WebApplication app = builder.Build();
        if (configureBuilder is null)
        {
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

    private static void TryWriteStartupError(Exception ex)
    {
        try
        {
            string? dir = Path.GetDirectoryName(DefaultLogFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.AppendAllText(DefaultLogFilePath, $"{DateTimeOffset.UtcNow:O} [Critical] Startup failed: {ex}{Environment.NewLine}");
        }
        catch (Exception logEx) when (logEx is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Failed to write startup log '{DefaultLogFilePath}': {logEx.Message}");
            System.Diagnostics.Debug.WriteLine($"Failed to write startup log '{DefaultLogFilePath}': {logEx}");
        }
    }

    private static X509Certificate2? FindAspNetDevCertificate()
    {
        const string aspNetDevCertOid = "1.3.6.1.4.1.311.84.1.1";
        HashSet<string> trustedThumbprints = new(StringComparer.OrdinalIgnoreCase);
        foreach (StoreLocation location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            using var rootStore = new X509Store(StoreName.Root, location);
            rootStore.Open(OpenFlags.ReadOnly);
            foreach (X509Certificate2 cert in rootStore.Certificates)
            {
                trustedThumbprints.Add(cert.Thumbprint);
            }
        }

        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        return store.Certificates
            .OfType<X509Certificate2>()
            .Where(c => c.HasPrivateKey
                && c.NotBefore <= now
                && c.NotAfter >= now
                && c.Extensions.OfType<X509Extension>().Any(e => e.Oid?.Value == aspNetDevCertOid))
            .OrderByDescending(c => trustedThumbprints.Contains(c.Thumbprint))
            .ThenByDescending(c => c.NotAfter)
            .FirstOrDefault();
    }
}
