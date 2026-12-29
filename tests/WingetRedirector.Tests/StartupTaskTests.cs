using System.Text.Json;
using System.Text.Json.Nodes;
using Shmuelie.Dsc.Hosting;
using Windows.ApplicationModel;
using WingetRedirector.Core;
using WingetRedirector.Core.Dsc;
using WingetRedirector.Server;
using Xunit;

namespace WingetRedirector.Tests;

public sealed class StartupTaskTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;

    public StartupTaskTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "wlr-startup-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, "appsettings.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(StartupTaskState.Disabled, AppStartupState.Disabled)]
    [InlineData(StartupTaskState.DisabledByUser, AppStartupState.DisabledByUser)]
    [InlineData(StartupTaskState.Enabled, AppStartupState.Enabled)]
    [InlineData(StartupTaskState.DisabledByPolicy, AppStartupState.DisabledByPolicy)]
    [InlineData(StartupTaskState.EnabledByPolicy, AppStartupState.EnabledByPolicy)]
    public void MapState_MapsAllWinRtStartupTaskStates(StartupTaskState winrtState, AppStartupState expected)
    {
        Assert.Equal(expected, WindowsStartupTaskService.MapState(winrtState));
    }

    [Fact]
    public async Task WindowsStartupTaskService_WhenUnpackaged_ReturnsUnpackagedWithoutThrowing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var service = new WindowsStartupTaskService(hasPackageIdentity: () => false);

        Assert.Equal(AppStartupState.Unpackaged, await service.GetStateAsync(ct));
        Assert.Equal(AppStartupState.Unpackaged, await service.EnableAsync(ct));
        Assert.Equal(AppStartupState.Unpackaged, await service.DisableAsync(ct));
    }

    [Fact]
    public void TrayMenu_ReflectsStartupTaskStatesAndHidesWhenUnpackaged()
    {
        TrayMenuState BaseState(AppStartupState startupState, bool inProgress = false) => new(
            AppVersion: "0.7.1",
            ServerRunning: true,
            CertificateStatus: HttpsCertificateStatus.Trusted,
            ServerUrl: "https://localhost:47443",
            PackageCount: 1,
            SourceCount: 0,
            InspectedEntryCount: 0,
            SourceOperationInProgress: false,
            CertificateOperationInProgress: false,
            StartupState: startupState,
            StartupOperationInProgress: inProgress);

        // Unpackaged hides the menu item.
        IReadOnlyList<TrayMenuItem> unpackaged = TrayApplicationContext.BuildMenuItems(BaseState(AppStartupState.Unpackaged));
        Assert.DoesNotContain(unpackaged, i => i.Id == TrayApplicationContext.MenuStartWithWindows);

        // Enabled -> checked & enabled.
        TrayMenuItem enabledItem = Assert.Single(
            TrayApplicationContext.BuildMenuItems(BaseState(AppStartupState.Enabled)),
            i => i.Id == TrayApplicationContext.MenuStartWithWindows);
        Assert.True(enabledItem.IsChecked);
        Assert.True(enabledItem.IsEnabled);
        Assert.Equal("Start with Windows", enabledItem.Text);

        // Disabled -> unchecked & enabled.
        TrayMenuItem disabledItem = Assert.Single(
            TrayApplicationContext.BuildMenuItems(BaseState(AppStartupState.Disabled)),
            i => i.Id == TrayApplicationContext.MenuStartWithWindows);
        Assert.False(disabledItem.IsChecked);
        Assert.True(disabledItem.IsEnabled);

        // DisabledByUser -> unchecked & enabled (clicking opens ms-settings:startupapps).
        TrayMenuItem disabledByUserItem = Assert.Single(
            TrayApplicationContext.BuildMenuItems(BaseState(AppStartupState.DisabledByUser)),
            i => i.Id == TrayApplicationContext.MenuStartWithWindows);
        Assert.False(disabledByUserItem.IsChecked);
        Assert.True(disabledByUserItem.IsEnabled);

        // EnabledByPolicy -> checked & disabled.
        TrayMenuItem enabledPolicyItem = Assert.Single(
            TrayApplicationContext.BuildMenuItems(BaseState(AppStartupState.EnabledByPolicy)),
            i => i.Id == TrayApplicationContext.MenuStartWithWindows);
        Assert.True(enabledPolicyItem.IsChecked);
        Assert.False(enabledPolicyItem.IsEnabled);
        Assert.Contains("Policy", enabledPolicyItem.Text, StringComparison.OrdinalIgnoreCase);

        // DisabledByPolicy -> unchecked & disabled.
        TrayMenuItem disabledPolicyItem = Assert.Single(
            TrayApplicationContext.BuildMenuItems(BaseState(AppStartupState.DisabledByPolicy)),
            i => i.Id == TrayApplicationContext.MenuStartWithWindows);
        Assert.False(disabledPolicyItem.IsChecked);
        Assert.False(disabledPolicyItem.IsEnabled);

        // In-progress disables menu item.
        TrayMenuItem busyItem = Assert.Single(
            TrayApplicationContext.BuildMenuItems(BaseState(AppStartupState.Disabled, inProgress: true)),
            i => i.Id == TrayApplicationContext.MenuStartWithWindows);
        Assert.False(busyItem.IsEnabled);
        Assert.Contains("Updating", busyItem.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteStartupToggleAsync_HandlesEnableDisableAndDisabledByUserSettingsLaunch()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var launcher = new FakeUriLauncher();

        // Disabled -> Enabled
        var service = new FakeStartupTaskService(AppStartupState.Disabled);
        TrayStartupToggleResult enabled = await TrayApplicationContext.ExecuteStartupToggleAsync(service, launcher, ct);
        Assert.Equal(AppStartupState.Enabled, enabled.UpdatedState);
        Assert.Equal(TrayBalloonSeverity.Info, enabled.BalloonSeverity);
        Assert.False(enabled.OpenedSettingsUri);
        Assert.Empty(launcher.OpenedUris);

        // Enabled -> Disabled
        TrayStartupToggleResult disabled = await TrayApplicationContext.ExecuteStartupToggleAsync(service, launcher, ct);
        Assert.Equal(AppStartupState.Disabled, disabled.UpdatedState);
        Assert.Equal(TrayBalloonSeverity.Info, disabled.BalloonSeverity);
        Assert.Empty(launcher.OpenedUris);

        // DisabledByUser -> warning balloon + opens ms-settings:startupapps
        var blockedService = new FakeStartupTaskService(AppStartupState.DisabledByUser);
        TrayStartupToggleResult blocked = await TrayApplicationContext.ExecuteStartupToggleAsync(blockedService, launcher, ct);
        Assert.Equal(AppStartupState.DisabledByUser, blocked.UpdatedState);
        Assert.Equal(TrayBalloonSeverity.Warning, blocked.BalloonSeverity);
        Assert.True(blocked.OpenedSettingsUri);
        Assert.Equal([WindowsStartupTaskService.StartupAppsSettingsUri], launcher.OpenedUris);
    }

    [Fact]
    public async Task StartupCommandRunner_StatusEnableDisableAndErrorCases()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var service = new FakeStartupTaskService(AppStartupState.Disabled);

        // status --json
        (int stExit, string stOut, string stErr) = await RunCliAsync(["status", "--json"], service, ct);
        Assert.Equal(0, stExit);
        Assert.Equal(string.Empty, stErr);
        JsonObject statusJson = JsonNode.Parse(stOut)!.AsObject();
        Assert.Equal("Disabled", statusJson["State"]!.GetValue<string>());
        Assert.False(statusJson["Enabled"]!.GetValue<bool>());
        Assert.True(statusJson["Available"]!.GetValue<bool>());

        // enable -> succeeds
        (int enExit, string enOut, string enErr) = await RunCliAsync(["enable"], service, ct);
        Assert.Equal(0, enExit);
        Assert.Contains("enabled", enOut, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, enErr);

        // disable -> succeeds
        (int disExit, string disOut, string disErr) = await RunCliAsync(["disable"], service, ct);
        Assert.Equal(0, disExit);
        Assert.Contains("disabled", disOut, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, disErr);

        // DisabledByUser -> enable fails with non-zero exit and settings URI guidance
        var userBlocked = new FakeStartupTaskService(AppStartupState.DisabledByUser);
        (int ubExit, _, string ubErr) = await RunCliAsync(["enable"], userBlocked, ct);
        Assert.Equal(1, ubExit);
        Assert.Contains("ms-settings:startupapps", ubErr, StringComparison.OrdinalIgnoreCase);

        // EnabledByPolicy -> disable fails with non-zero exit
        var policyEnforced = new FakeStartupTaskService(AppStartupState.EnabledByPolicy);
        (int peExit, _, string peErr) = await RunCliAsync(["disable"], policyEnforced, ct);
        Assert.Equal(1, peExit);
        Assert.Contains("policy", peErr, StringComparison.OrdinalIgnoreCase);

        // Unpackaged -> status succeeds (Available=false), enable/disable fail with non-zero exit
        var unpackaged = new FakeStartupTaskService(AppStartupState.Unpackaged);
        (int unpStatusExit, string unpStatusOut, _) = await RunCliAsync(["status", "--json"], unpackaged, ct);
        Assert.Equal(0, unpStatusExit);
        Assert.False(JsonNode.Parse(unpStatusOut)!["Available"]!.GetValue<bool>());
        (int unpEnExit, _, string unpEnErr) = await RunCliAsync(["enable"], unpackaged, ct);
        Assert.Equal(1, unpEnExit);
        Assert.Contains("MSIX", unpEnErr, StringComparison.OrdinalIgnoreCase);

        // Unknown subcommand -> exit code 2
        (int badExit, _, _) = await RunCliAsync(["bogus"], service, ct);
        Assert.Equal(2, badExit);
    }

    [Fact]
    public void DscStartupResource_GetTestSetWhatIfExportAndFailures()
    {
        var service = new FakeStartupTaskService(AppStartupState.Disabled);

        // get
        (int getExit, string getOut, string getErr) = RunDsc(["startup", "get"], null, service);
        Assert.Equal(DscHostExitCodes.Success, getExit);
        Assert.Equal(string.Empty, getErr);
        JsonObject getState = JsonNode.Parse(getOut)!.AsObject();
        Assert.False(getState["Enabled"]!.GetValue<bool>());
        Assert.Equal("Disabled", getState["State"]!.GetValue<string>());

        // test drift (desired Enabled=true)
        (int testExit, string testOut, _) = RunDsc(["startup", "test"], """{"enabled": true}""", service);
        Assert.Equal(DscHostExitCodes.Success, testExit);
        string[] testLines = SplitLines(testOut);
        Assert.Equal(2, testLines.Length);
        Assert.False(JsonNode.Parse(testLines[0])!["_inDesiredState"]!.GetValue<bool>());
        Assert.Equal(["Enabled"], JsonNode.Parse(testLines[1])!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        // set --what-if simulates without mutating service
        (int whatIfExit, string whatIfOut, _) = RunDsc(["startup", "set", "--what-if"], """{"Enabled": true}""", service);
        Assert.Equal(DscHostExitCodes.Success, whatIfExit);
        string[] whatIfLines = SplitLines(whatIfOut);
        Assert.True(JsonNode.Parse(whatIfLines[0])!["Enabled"]!.GetValue<bool>());
        Assert.Equal(["Enabled"], JsonNode.Parse(whatIfLines[1])!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(AppStartupState.Disabled, service.State);

        // set Enabled=true mutates service
        (int setExit, string setOut, _) = RunDsc(["startup", "set"], """{"Enabled": true}""", service);
        Assert.Equal(DscHostExitCodes.Success, setExit);
        Assert.Equal(AppStartupState.Enabled, service.State);
        Assert.True(JsonNode.Parse(SplitLines(setOut)[0])!["Enabled"]!.GetValue<bool>());

        // export emits JSONL with the current startup state
        (int expExit, string expOut, _) = RunDsc(["startup", "export"], null, service);
        Assert.Equal(DscHostExitCodes.Success, expExit);
        string[] expLines = SplitLines(expOut);
        Assert.Single(expLines);
        JsonObject expObj = JsonNode.Parse(expLines[0])!.AsObject();
        Assert.True(expObj["Enabled"]!.GetValue<bool>());
        Assert.Equal("Enabled", expObj["State"]!.GetValue<string>());

        // set fails with non-zero exit when DisabledByUser / Unpackaged / EnabledByPolicy cannot be satisfied
        var blocked = new FakeStartupTaskService(AppStartupState.DisabledByUser);
        (int failExit, _, string failErr) = RunDsc(["startup", "set"], """{"Enabled": true}""", blocked);
        Assert.NotEqual(DscHostExitCodes.Success, failExit);
        Assert.Contains("ms-settings:startupapps", failErr, StringComparison.OrdinalIgnoreCase);

        var unpackaged = new FakeStartupTaskService(AppStartupState.Unpackaged);
        (int unpExit, _, string unpErr) = RunDsc(["startup", "set"], """{"Enabled": true}""", unpackaged);
        Assert.NotEqual(DscHostExitCodes.Success, unpExit);
        Assert.Contains("MSIX", unpErr, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(
        string[] args,
        IStartupTaskService service,
        CancellationToken ct)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = await StartupCommandRunner.RunAsync(args, stdout, stderr, service, ct);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private (int ExitCode, string Stdout, string Stderr) RunDsc(
        string[] args,
        string? stdinJson,
        IStartupTaskService service)
    {
        using var stdin = new StringReader(stdinJson ?? string.Empty);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = DscCommandRunner.Run(
            args,
            _configPath,
            stdin,
            stdout,
            stderr,
            isStdinRedirected: stdinJson is not null,
            startupTaskService: service);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string[] SplitLines(string text)
        => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    private sealed class FakeStartupTaskService(AppStartupState initialState) : IStartupTaskService
    {
        public string TaskId => WindowsStartupTaskService.DefaultTaskId;

        public AppStartupState State { get; set; } = initialState;

        public Task<AppStartupState> GetStateAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(State);

        public Task<AppStartupState> EnableAsync(CancellationToken cancellationToken = default)
        {
            if (State == AppStartupState.Disabled)
            {
                State = AppStartupState.Enabled;
            }

            return Task.FromResult(State);
        }

        public Task<AppStartupState> DisableAsync(CancellationToken cancellationToken = default)
        {
            if (State == AppStartupState.Enabled)
            {
                State = AppStartupState.Disabled;
            }

            return Task.FromResult(State);
        }
    }

    private sealed class FakeUriLauncher : ISettingsUriLauncher
    {
        public List<string> OpenedUris { get; } = [];

        public bool TryOpenUri(string uri)
        {
            OpenedUris.Add(uri);
            return true;
        }
    }
}
