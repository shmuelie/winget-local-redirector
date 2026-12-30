using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.XamlTypeInfo;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.ViewManagement;
using WingetRedirector.Core;

namespace WingetRedirector.Server;

internal sealed partial class TrayXamlApplication : Application, IXamlMetadataProvider
{
    private readonly XamlControlsXamlMetaDataProvider _provider = new();

    public void EnsureResourcesLoaded()
    {
        if (Resources.MergedDictionaries.Count == 0)
        {
            Resources.MergedDictionaries.Add(new XamlControlsResources());
        }
    }

    public IXamlType GetXamlType(Type type) => _provider.GetXamlType(type);

    public IXamlType GetXamlType(string fullName) => _provider.GetXamlType(fullName);

    public XmlnsDefinition[] GetXmlnsDefinitions() => _provider.GetXmlnsDefinitions();
}

internal sealed unsafe partial class WinUiTrayContextMenuHost : ITrayContextMenuHost
{
    private const uint WsPopup = 0x80000000;
    private const uint WsExTopMost = 0x00000008;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExLayered = 0x00080000;
    private const uint LwaAlpha = 0x00000002;
    private const uint SwpShowWindow = 0x0040;
    private const int SwHide = 0;
    private static readonly nint HwndTopMost = new(-1);

    private readonly ILogger? _logger;
    private readonly string _popupWindowClassName;
    private readonly nint _wndProcPtr;
    private UISettings? _uiSettings;
    private AccessibilitySettings? _accessibilitySettings;
    private DispatcherQueueController? _dispatcherQueueController;
    private TrayXamlApplication? _xamlApplication;
    private WindowsXamlManager? _windowsXamlManager;
    private DesktopWindowXamlSource? _xamlSource;
    private Grid? _rootGrid;
    private MenuFlyout? _activeFlyout;
    private nint _popupHwnd;
    private bool _initialized;
    private bool _initializationFailed;
    private bool _disposed;

    public WinUiTrayContextMenuHost(ILogger? logger = null)
    {
        _logger = logger;
        _popupWindowClassName = $"WingetLocalRedirectorXamlHost_{Guid.NewGuid():N}";
        _wndProcPtr = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&PopupWindowProc;
    }

    public bool PreTranslateMessage(nint msgPtr)
    {
        if (!_initialized || _disposed || msgPtr == nint.Zero)
        {
            return false;
        }

        return ContentPreTranslateMessage(msgPtr);
    }

    public bool TryShowContextMenu(
        nint ownerHwnd,
        int screenX,
        int screenY,
        IReadOnlyList<TrayMenuItem> items,
        Action<int> onCommand)
    {
        if (_disposed || _initializationFailed)
        {
            return false;
        }

        if (!EnsureInitialized())
        {
            return false;
        }

        if (_rootGrid is null || _xamlSource is null || _popupHwnd == nint.Zero)
        {
            return false;
        }

        try
        {
            _activeFlyout?.Hide();

            ElementTheme theme = ResolveCurrentElementTheme();
            _rootGrid.RequestedTheme = theme;

            _ = SetWindowPos(_popupHwnd, HwndTopMost, screenX, screenY, 1, 1, SwpShowWindow);
            _xamlSource.SiteBridge.MoveAndResize(new RectInt32(0, 0, 1, 1));
            _ = SetForegroundWindow(_popupHwnd);

            MenuFlyout flyout = BuildMenuFlyout(items, theme, onCommand);
            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeFlyout, flyout))
                {
                    _activeFlyout = null;
                }

                if (_popupHwnd != nint.Zero)
                {
                    _ = ShowWindow(_popupHwnd, SwHide);
                }
            };

            _activeFlyout = flyout;
            flyout.ShowAt(
                _rootGrid,
                new FlyoutShowOptions
                {
                    Position = new Point(0, 0),
                    Placement = FlyoutPlacementMode.TopEdgeAlignedLeft,
                    ShowMode = FlyoutShowMode.Standard,
                });

            _ = _xamlSource.NavigateFocus(
                new XamlSourceFocusNavigationRequest(XamlSourceFocusNavigationReason.Programmatic));
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "WinUI 3 MenuFlyout failed to display; falling back to native Win32 menu.");
            if (_popupHwnd != nint.Zero)
            {
                _ = ShowWindow(_popupHwnd, SwHide);
            }

            return false;
        }
    }

    public void OnSystemThemeChanged()
    {
        ApplyCurrentThemeToIsland();
    }

    internal static ElementTheme ResolveElementTheme(bool isHighContrast, byte backgroundR, byte backgroundG, byte backgroundB)
    {
        if (isHighContrast)
        {
            return ElementTheme.Default;
        }

        int luminance = (5 * backgroundG) + (2 * backgroundR) + backgroundB;
        return luminance < (8 * 128) ? ElementTheme.Dark : ElementTheme.Light;
    }

    private ElementTheme ResolveCurrentElementTheme()
    {
        try
        {
            _accessibilitySettings ??= new AccessibilitySettings();
            _uiSettings ??= new UISettings();
            bool highContrast = _accessibilitySettings.HighContrast;
            Color background = _uiSettings.GetColorValue(UIColorType.Background);
            return ResolveElementTheme(highContrast, background.R, background.G, background.B);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to query Windows UI theme; using ElementTheme.Default.");
            return ElementTheme.Default;
        }
    }

    private void ApplyCurrentThemeToIsland()
    {
        if (!_initialized || _disposed)
        {
            return;
        }

        DispatcherQueue? queue = _dispatcherQueueController?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
        if (queue is null)
        {
            return;
        }

        _ = queue.TryEnqueue(() =>
        {
            if (_disposed || _rootGrid is null)
            {
                return;
            }

            ElementTheme theme = ResolveCurrentElementTheme();
            _rootGrid.RequestedTheme = theme;
            if (_activeFlyout is not null)
            {
                _activeFlyout.MenuFlyoutPresenterStyle = CreatePresenterStyle(theme);
            }
        });
    }

    private bool EnsureInitialized()
    {
        if (_initialized)
        {
            return true;
        }

        if (_initializationFailed)
        {
            return false;
        }

        try
        {
            if (DispatcherQueue.GetForCurrentThread() is null)
            {
                _dispatcherQueueController = DispatcherQueueController.CreateOnCurrentThread();
            }

            _xamlApplication = new TrayXamlApplication();
            _windowsXamlManager = WindowsXamlManager.InitializeForCurrentThread();
            _xamlApplication.EnsureResourcesLoaded();

            _popupHwnd = CreateTransparentPopupHostWindow();
            if (_popupHwnd == nint.Zero)
            {
                throw new InvalidOperationException($"CreateWindowExW failed for XAML Island host ({Marshal.GetLastWin32Error()}).");
            }

            _xamlSource = new DesktopWindowXamlSource();
            _xamlSource.Initialize(Win32Interop.GetWindowIdFromWindow(_popupHwnd));
            _rootGrid = new Grid
            {
                RequestedTheme = ResolveCurrentElementTheme(),
            };
            _xamlSource.Content = _rootGrid;
            _xamlSource.SiteBridge.MoveAndResize(new RectInt32(0, 0, 1, 1));

            _initialized = true;
            return true;
        }
        catch (Exception ex)
        {
            _initializationFailed = true;
            _logger?.LogWarning(ex, "Failed to initialize WinUI 3 XAML Island context menu host; falling back to Win32 popup menu.");
            CleanupXamlResources();
            return false;
        }
    }

    private static Style CreatePresenterStyle(ElementTheme theme)
    {
        var style = new Style(typeof(MenuFlyoutPresenter));
        style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, theme));
        return style;
    }

    private static MenuFlyout BuildMenuFlyout(
        IReadOnlyList<TrayMenuItem> items,
        ElementTheme theme,
        Action<int> onCommand)
    {
        var flyout = new MenuFlyout
        {
            ShouldConstrainToRootBounds = false,
            MenuFlyoutPresenterStyle = CreatePresenterStyle(theme),
        };

        foreach (TrayMenuItem item in items)
        {
            if (item.IsSeparator || item.Kind == TrayMenuItemKind.Separator)
            {
                flyout.Items.Add(new MenuFlyoutSeparator());
                continue;
            }

            string text = item.Text ?? string.Empty;
            if (item.Kind == TrayMenuItemKind.Toggle)
            {
                var toggleItem = new ToggleMenuFlyoutItem
                {
                    Text = text,
                    IsChecked = item.IsChecked,
                    IsEnabled = item.IsEnabled,
                };
                if (!string.IsNullOrEmpty(item.Glyph))
                {
                    toggleItem.Icon = new FontIcon { Glyph = item.Glyph };
                }

                AutomationProperties.SetName(toggleItem, text);
                int commandId = item.Id;
                toggleItem.Click += (_, _) => onCommand(commandId);
                flyout.Items.Add(toggleItem);
                continue;
            }

            var menuItem = new MenuFlyoutItem
            {
                Text = text,
                IsEnabled = item.Kind != TrayMenuItemKind.Header && item.IsEnabled,
            };
            if (!string.IsNullOrEmpty(item.Glyph))
            {
                menuItem.Icon = new FontIcon { Glyph = item.Glyph };
            }

            AutomationProperties.SetName(menuItem, text);
            if (item.Kind == TrayMenuItemKind.Action && item.IsEnabled)
            {
                int commandId = item.Id;
                menuItem.Click += (_, _) => onCommand(commandId);
            }

            flyout.Items.Add(menuItem);
        }

        return flyout;
    }

    private nint CreateTransparentPopupHostWindow()
    {
        nint hInstance = GetModuleHandleW(null);
        fixed (char* classPtr = _popupWindowClassName)
        {
            var wc = new WndClassExW
            {
                cbSize = (uint)sizeof(WndClassExW),
                lpfnWndProc = _wndProcPtr,
                hInstance = hInstance,
                lpszClassName = classPtr,
            };
            ushort atom = RegisterClassExW(ref wc);
            if (atom == 0)
            {
                return nint.Zero;
            }
        }

        nint hwnd = CreateWindowExW(
            WsExToolWindow | WsExTopMost | WsExLayered,
            _popupWindowClassName,
            "WinGet Local Redirector Tray Menu Host",
            WsPopup,
            0,
            0,
            1,
            1,
            nint.Zero,
            nint.Zero,
            hInstance,
            nint.Zero);

        if (hwnd != nint.Zero)
        {
            _ = SetLayeredWindowAttributes(hwnd, 0, 0, LwaAlpha);
        }

        return hwnd;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        CleanupXamlResources();
    }

    private void CleanupXamlResources()
    {
        try
        {
            _activeFlyout?.Hide();
        }
        catch
        {
        }
        _activeFlyout = null;

        try
        {
            _xamlSource?.Dispose();
        }
        catch
        {
        }
        _xamlSource = null;
        _rootGrid = null;

        if (_popupHwnd != nint.Zero)
        {
            _ = DestroyWindow(_popupHwnd);
            _popupHwnd = nint.Zero;
        }

        try
        {
            _windowsXamlManager?.Dispose();
        }
        catch
        {
        }
        _windowsXamlManager = null;

        try
        {
            _dispatcherQueueController?.ShutdownQueue();
        }
        catch
        {
        }
        _dispatcherQueueController = null;
        _xamlApplication = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint PopupWindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
        => DefWindowProcW(hwnd, msg, wParam, lParam);

    [LibraryImport("Microsoft.UI.Windowing.Core.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ContentPreTranslateMessage(nint msg);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? lpModuleName);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial ushort RegisterClassExW(ref WndClassExW lpwcx);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hwnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hwnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint hwnd, uint msg, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public char* lpszMenuName;
        public char* lpszClassName;
        public nint hIconSm;
    }
}
