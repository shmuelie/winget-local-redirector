using System.Diagnostics;
using System.Text.Json.Serialization;
using Windows.ApplicationModel;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace WingetRedirector.Core;

[JsonConverter(typeof(JsonStringEnumConverter<AppStartupState>))]
public enum AppStartupState
{
    Unpackaged = 0,
    Enabled = 1,
    Disabled = 2,
    DisabledByUser = 3,
    DisabledByPolicy = 4,
    EnabledByPolicy = 5,
}

public static class AppStartupStateExtensions
{
    public static bool IsEnabled(this AppStartupState state)
        => state is AppStartupState.Enabled or AppStartupState.EnabledByPolicy;

    public static bool IsPolicyControlled(this AppStartupState state)
        => state is AppStartupState.DisabledByPolicy or AppStartupState.EnabledByPolicy;
}

public sealed record StartupTaskStatusOutput(
    string TaskId,
    AppStartupState State,
    bool Enabled,
    bool Available,
    string Message);

public interface IStartupTaskService
{
    string TaskId { get; }

    Task<AppStartupState> GetStateAsync(CancellationToken cancellationToken = default);

    Task<AppStartupState> EnableAsync(CancellationToken cancellationToken = default);

    Task<AppStartupState> DisableAsync(CancellationToken cancellationToken = default);
}

public interface ISettingsUriLauncher
{
    bool TryOpenUri(string uri);
}

public sealed class ShellSettingsUriLauncher : ISettingsUriLauncher
{
    public bool TryOpenUri(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return false;
        }

        try
        {
            _ = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}

public sealed class WindowsStartupTaskService : IStartupTaskService
{
    public const string DefaultTaskId = "WingetLocalRedirectorTray";
    public const string StartupAppsSettingsUri = "ms-settings:startupapps";

    private readonly Func<bool> _hasPackageIdentity;

    public WindowsStartupTaskService(
        string taskId = DefaultTaskId,
        Func<bool>? hasPackageIdentity = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        TaskId = taskId;
        _hasPackageIdentity = hasPackageIdentity ?? DetectPackageIdentity;
    }

    public string TaskId { get; }

    public static unsafe bool DetectPackageIdentity()
    {
        uint length = 0;
        WIN32_ERROR err = PInvoke.GetCurrentPackageFullName(ref length, default);
        return err is WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER or WIN32_ERROR.ERROR_SUCCESS;
    }

    public static string? TryGetCurrentPackageFamilyName()
    {
        uint length = 0;
        WIN32_ERROR err = PInvoke.GetCurrentPackageFamilyName(ref length, default);
        if (err != WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER || length == 0)
        {
            return null;
        }

        char[] buffer = new char[length];
        err = PInvoke.GetCurrentPackageFamilyName(ref length, buffer.AsSpan());
        if (err != WIN32_ERROR.ERROR_SUCCESS || length == 0)
        {
            return null;
        }

        int charCount = Math.Min((int)length, buffer.Length);
        while (charCount > 0 && buffer[charCount - 1] == '\0')
        {
            charCount--;
        }

        return charCount > 0 ? new string(buffer, 0, charCount) : null;
    }

    internal static AppStartupState MapState(StartupTaskState state) => state switch
    {
        StartupTaskState.Disabled => AppStartupState.Disabled,
        StartupTaskState.DisabledByUser => AppStartupState.DisabledByUser,
        StartupTaskState.Enabled => AppStartupState.Enabled,
        StartupTaskState.DisabledByPolicy => AppStartupState.DisabledByPolicy,
        StartupTaskState.EnabledByPolicy => AppStartupState.EnabledByPolicy,
        _ => AppStartupState.Disabled,
    };

    public static string FormatMessage(AppStartupState state, bool? desiredEnabled = null) => (state, desiredEnabled) switch
    {
        (AppStartupState.Unpackaged, _) =>
            "Auto-start with Windows is only available for MSIX-packaged installations.",
        (AppStartupState.DisabledByUser, true) =>
            $"Auto-start was disabled in Windows Settings or Task Manager and cannot be re-enabled programmatically. Re-enable it in Windows Settings -> Apps -> Startup ({StartupAppsSettingsUri}).",
        (AppStartupState.DisabledByUser, _) =>
            $"Auto-start is disabled by user in Windows Settings -> Apps -> Startup ({StartupAppsSettingsUri}).",
        (AppStartupState.DisabledByPolicy, true) =>
            "Auto-start cannot be enabled because it is disabled by administrator or group policy.",
        (AppStartupState.DisabledByPolicy, _) =>
            "Auto-start is disabled by administrator or group policy.",
        (AppStartupState.EnabledByPolicy, false) =>
            "Auto-start cannot be disabled because it is enforced by administrator or group policy.",
        (AppStartupState.EnabledByPolicy, _) =>
            "Auto-start is enabled by administrator or group policy.",
        (AppStartupState.Enabled, true) =>
            "Auto-start with Windows is enabled.",
        (AppStartupState.Enabled, _) =>
            "Auto-start with Windows is enabled.",
        (AppStartupState.Disabled, false) =>
            "Auto-start with Windows is disabled.",
        (AppStartupState.Disabled, true) =>
            "Auto-start with Windows could not be enabled.",
        _ =>
            "Auto-start with Windows is disabled.",
    };

    public async Task<AppStartupState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        if (!_hasPackageIdentity())
        {
            return AppStartupState.Unpackaged;
        }

        StartupTask task = await StartupTask.GetAsync(TaskId).AsTask(cancellationToken).ConfigureAwait(false);
        return MapState(task.State);
    }

    public async Task<AppStartupState> EnableAsync(CancellationToken cancellationToken = default)
    {
        if (!_hasPackageIdentity())
        {
            return AppStartupState.Unpackaged;
        }

        StartupTask task = await StartupTask.GetAsync(TaskId).AsTask(cancellationToken).ConfigureAwait(false);
        AppStartupState current = MapState(task.State);
        if (current != AppStartupState.Disabled)
        {
            return current;
        }

        StartupTaskState updated = await task.RequestEnableAsync().AsTask(cancellationToken).ConfigureAwait(false);
        return MapState(updated);
    }

    public async Task<AppStartupState> DisableAsync(CancellationToken cancellationToken = default)
    {
        if (!_hasPackageIdentity())
        {
            return AppStartupState.Unpackaged;
        }

        StartupTask task = await StartupTask.GetAsync(TaskId).AsTask(cancellationToken).ConfigureAwait(false);
        AppStartupState current = MapState(task.State);
        if (current != AppStartupState.Enabled)
        {
            return current;
        }

        task.Disable();
        return MapState(task.State);
    }
}
