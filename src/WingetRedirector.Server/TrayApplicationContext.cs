using System.Diagnostics;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Cache;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Server;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly WebApplication _app;
    private readonly Form _ownerForm;
    private readonly Icon? _ownedTrayIcon;
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ILogger<TrayApplicationContext> _logger;
    private readonly string _userConfigPath;
    private readonly string _logFilePath;

    public TrayApplicationContext(
        WebApplication app,
        TrayParentWindowProvider windowProvider,
        string userConfigPath,
        string logFilePath)
    {
        _app = app;
        _userConfigPath = userConfigPath;
        _logFilePath = logFilePath;
        _logger = app.Services.GetRequiredService<ILogger<TrayApplicationContext>>();

        _ownerForm = new Form
        {
            ShowInTaskbar = false,
            WindowState = FormWindowState.Minimized,
            FormBorderStyle = FormBorderStyle.FixedToolWindow,
            Opacity = 0,
        };
        _ = _ownerForm.Handle;
        windowProvider.SetWindowHandle(_ownerForm.Handle);

        _ownedTrayIcon = LoadAppIcon();
        Icon trayIcon = _ownedTrayIcon ?? SystemIcons.Application;
        _ownerForm.Icon = trayIcon;

        string serverUrl = ResolveDisplayServerUrl();

        _statusItem = new ToolStripMenuItem($"v{Program.AppVersion} | Listening on {serverUrl}") { Enabled = false };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Copy 'winget source add' Command", null, (_, _) => CopyWinGetSourceAddCommand());
        menu.Items.Add("Sign In / Refresh ADO Credentials", null, async (_, _) => await SignInAsync().ConfigureAwait(false));
        menu.Items.Add("Open User Config", null, (_, _) => OpenUserConfig());
        menu.Items.Add("Open Logs", null, (_, _) => OpenLogs());
        menu.Items.Add("Refresh Build List", null, (_, _) => RefreshBuildList());
        menu.Items.Add("Clear Metadata Cache", null, (_, _) => ClearMetadataCache());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApplication());

        menu.Opening += (_, _) => UpdateStatusLabel();

        string trayTitle = $"WinGet Local Redirector ({serverUrl})";
        if (trayTitle.Length > 63)
        {
            trayTitle = trayTitle[..63];
        }

        _notifyIcon = new NotifyIcon
        {
            Icon = trayIcon,
            Text = trayTitle,
            ContextMenuStrip = menu,
            Visible = true,
        };
    }

    internal static Icon? LoadAppIcon()
    {
        using Stream? stream = typeof(TrayApplicationContext).Assembly
            .GetManifestResourceStream("WingetRedirector.Server.Assets.app.ico");
        if (stream is null)
        {
            return null;
        }

        return new Icon(stream, SystemInformation.SmallIconSize);
    }

    private void UpdateStatusLabel()
    {
        RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        IMetadataCache cache = _app.Services.GetRequiredService<IMetadataCache>();
        int pkgCount = opts.Packages.Count + opts.FeedPackages.Count;
        int sourceCount = opts.PipelineSources.Count + opts.FeedSources.Count;
        _statusItem.Text = $"v{Program.AppVersion} | {ResolveDisplayServerUrl()} | {pkgCount} pkg(s), {sourceCount} source(s) | {cache.InspectedEntryCount} cached";
    }

    private void CopyWinGetSourceAddCommand()
    {
        RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        string serverUrl = ResolveDisplayServerUrl();
        string cmd = string.IsNullOrEmpty(opts.CallerHeaderSecret)
            ? $"winget source add -n \"{opts.SourceIdentifier}\" -a \"{serverUrl}\" -t \"Microsoft.Rest\""
            : $"winget source add -n \"{opts.SourceIdentifier}\" -a \"{serverUrl}\" -t \"Microsoft.Rest\" --header \"{opts.CallerHeaderSecret}\"";
        Clipboard.SetText(cmd);
        _notifyIcon.ShowBalloonTip(2500, "WinGet Local Redirector", $"Copied command to clipboard:\n{cmd}", ToolTipIcon.Info);
    }

    private string ResolveDisplayServerUrl()
    {
        IServerAddressesFeature? addresses = _app.Services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>();
        string? bound = addresses?.Addresses.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(bound) && Uri.TryCreate(bound, UriKind.Absolute, out Uri? uri))
        {
            return $"https://localhost:{uri.Port}";
        }

        RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        return $"https://localhost:{opts.Port}";
    }

    private async Task SignInAsync()
    {
        bool anyChanged = false;
        try
        {
            RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
            IAdoTokenProvider tokenProvider = _app.Services.GetRequiredService<IAdoTokenProvider>();
            foreach (string tenant in opts.Packages
                .Select(p => p.TenantId ?? opts.DefaultTenantId)
                .Concat(opts.PipelineSources.Select(s => s.TenantId ?? opts.DefaultTenantId))
                .Concat(opts.FeedPackages.Select(f => f.TenantId ?? opts.DefaultTenantId))
                .Concat(opts.FeedSources.Select(s => s.TenantId ?? opts.DefaultTenantId))
                .Append(opts.DefaultTenantId)
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                tokenProvider.Invalidate(tenant);
                anyChanged = true;
                _ = await tokenProvider.InteractiveSignInAsync(tenant).ConfigureAwait(true);
            }

            _notifyIcon.ShowBalloonTip(2500, "WinGet Local Redirector", "Azure DevOps sign-in succeeded.", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Azure DevOps interactive sign-in failed.");
            _notifyIcon.ShowBalloonTip(4000, "WinGet Local Redirector", $"Sign-in failed: {ex.Message}", ToolTipIcon.Error);
        }
        finally
        {
            if (anyChanged)
            {
                _app.Services.GetRequiredService<IMetadataCache>().InvalidateDiscoveryCache();
            }
        }
    }

    private void OpenLogs()
    {
        string? dir = Path.GetDirectoryName(_logFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (!File.Exists(_logFilePath))
        {
            File.WriteAllText(_logFilePath, string.Empty);
        }

        Process.Start(new ProcessStartInfo(_logFilePath) { UseShellExecute = true });
    }

    private void OpenUserConfig()
    {
        string? dir = Path.GetDirectoryName(_userConfigPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (!File.Exists(_userConfigPath))
        {
            File.WriteAllText(_userConfigPath, """
                {
                  "Redirector": {
                    "Packages": []
                  }
                }
                """);
        }

        Process.Start(new ProcessStartInfo(_userConfigPath) { UseShellExecute = true });
    }

    private void RefreshBuildList()
    {
        _app.Services.GetRequiredService<IMetadataCache>().InvalidateDiscoveryCache();
        _notifyIcon.ShowBalloonTip(2000, "WinGet Local Redirector", "Build and artifact discovery cache refreshed.", ToolTipIcon.Info);
    }

    private void ClearMetadataCache()
    {
        _app.Services.GetRequiredService<IMetadataCache>().Clear();
        _notifyIcon.ShowBalloonTip(2000, "WinGet Local Redirector", "Metadata and SHA-256 cache cleared.", ToolTipIcon.Info);
    }

    private void ExitApplication()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _ownerForm.Dispose();
        _ownedTrayIcon?.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _notifyIcon.Dispose();
            _ownerForm.Dispose();
            _ownedTrayIcon?.Dispose();
        }
        base.Dispose(disposing);
    }
}
