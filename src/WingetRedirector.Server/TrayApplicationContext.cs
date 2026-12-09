using System.Diagnostics;
using Microsoft.Extensions.Options;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Cache;
using WingetRedirector.Core.Configuration;

namespace WingetRedirector.Server;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly WebApplication _app;
    private readonly Form _ownerForm;
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly string _userConfigPath;

    public TrayApplicationContext(
        WebApplication app,
        TrayParentWindowProvider windowProvider,
        string userConfigPath)
    {
        _app = app;
        _userConfigPath = userConfigPath;

        _ownerForm = new Form
        {
            ShowInTaskbar = false,
            WindowState = FormWindowState.Minimized,
            FormBorderStyle = FormBorderStyle.FixedToolWindow,
            Opacity = 0,
        };
        _ = _ownerForm.Handle;
        windowProvider.SetWindowHandle(_ownerForm.Handle);

        RedirectorOptions opts = app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        string serverUrl = $"https://localhost:{opts.Port}";

        _statusItem = new ToolStripMenuItem($"Listening on {serverUrl}") { Enabled = false };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Copy 'winget source add' Command", null, (_, _) => CopyWinGetSourceAddCommand());
        menu.Items.Add("Sign In / Refresh ADO Credentials", null, async (_, _) => await SignInAsync().ConfigureAwait(false));
        menu.Items.Add("Open User Config", null, (_, _) => OpenUserConfig());
        menu.Items.Add("Refresh Build List", null, (_, _) => RefreshBuildList());
        menu.Items.Add("Clear Metadata Cache", null, (_, _) => ClearMetadataCache());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApplication());

        menu.Opening += (_, _) => UpdateStatusLabel();

        _notifyIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = $"WinGet Local Redirector ({serverUrl})",
            ContextMenuStrip = menu,
            Visible = true,
        };
    }

    private void UpdateStatusLabel()
    {
        RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        IMetadataCache cache = _app.Services.GetRequiredService<IMetadataCache>();
        _statusItem.Text = $"https://localhost:{opts.Port} | {opts.Packages.Count} pkg(s), {opts.PipelineSources.Count} pipeline(s) | {cache.InspectedEntryCount} cached";
    }

    private void CopyWinGetSourceAddCommand()
    {
        RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
        string cmd = $"winget source add -n \"{opts.SourceIdentifier}\" -a \"https://localhost:{opts.Port}\" -t \"Microsoft.Rest\"";
        Clipboard.SetText(cmd);
        _notifyIcon.ShowBalloonTip(2500, "WinGet Local Redirector", $"Copied command to clipboard:\n{cmd}", ToolTipIcon.Info);
    }

    private async Task SignInAsync()
    {
        try
        {
            RedirectorOptions opts = _app.Services.GetRequiredService<IOptionsMonitor<RedirectorOptions>>().CurrentValue;
            IAdoTokenProvider tokenProvider = _app.Services.GetRequiredService<IAdoTokenProvider>();
            foreach (string tenant in opts.Packages
                .Select(p => p.TenantId ?? opts.DefaultTenantId)
                .Append(opts.DefaultTenantId)
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                _ = await tokenProvider.InteractiveSignInAsync(tenant).ConfigureAwait(true);
            }

            _notifyIcon.ShowBalloonTip(2500, "WinGet Local Redirector", "Azure DevOps sign-in succeeded.", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            _notifyIcon.ShowBalloonTip(4000, "WinGet Local Redirector", $"Sign-in failed: {ex.Message}", ToolTipIcon.Error);
        }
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
        _ = Task.Run(async () =>
        {
            await _app.StopAsync().ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
        });
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _notifyIcon.Dispose();
            _ownerForm.Dispose();
        }
        base.Dispose(disposing);
    }
}
