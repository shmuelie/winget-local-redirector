using System.Net;
using System.Security.Cryptography.X509Certificates;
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

    [STAThread]
    public static void Main(string[] args)
    {
        bool consoleMode = args.Contains("--console", StringComparer.OrdinalIgnoreCase)
            || args.Contains("--headless", StringComparer.OrdinalIgnoreCase);

        string[] filteredArgs = args
            .Where(a => !a.Equals("--console", StringComparison.OrdinalIgnoreCase)
                && !a.Equals("--headless", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (consoleMode)
        {
            WebApplication app = BuildWebApplication(filteredArgs, useTrayParentWindow: false);
            app.Run();
            return;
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
            return;
        }

        WebApplication trayApp = BuildWebApplication(filteredArgs, useTrayParentWindow: true);
        TrayParentWindowProvider windowProvider = (TrayParentWindowProvider)trayApp.Services.GetRequiredService<IParentWindowProvider>();

        trayApp.StartAsync().GetAwaiter().GetResult();
        using var context = new TrayApplicationContext(trayApp, windowProvider, DefaultUserConfigPath);
        Application.Run(context);
    }

    public static WebApplication BuildWebApplication(
        string[] args,
        bool useTrayParentWindow = false,
        Action<WebApplicationBuilder>? configureBuilder = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        builder.Configuration.AddJsonFile(DefaultUserConfigPath, optional: true, reloadOnChange: true);

        builder.Services.Configure<RedirectorOptions>(
            builder.Configuration.GetSection(RedirectorOptions.SectionName));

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

        if (configureBuilder is null && !args.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase)))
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

        WebApplication app = builder.Build();
        app.MapWinGetSourceEndpoints();
        return app;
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
