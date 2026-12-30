using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Memory;
using Windows.Win32.UI.WindowsAndMessaging;

namespace WingetRedirector.Core;

public enum TrayBalloonSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

public enum TrayMenuItemKind
{
    Action = 0,
    Header = 1,
    Toggle = 2,
    Separator = 3,
}

public sealed record TrayMenuItem(
    int Id,
    string? Text,
    bool IsEnabled = true,
    bool IsSeparator = false,
    bool IsChecked = false,
    TrayMenuItemKind Kind = TrayMenuItemKind.Action,
    string? Glyph = null);

public interface ITrayContextMenuHost : IDisposable
{
    bool PreTranslateMessage(nint msgPtr);

    bool TryShowContextMenu(
        nint ownerHwnd,
        int screenX,
        int screenY,
        IReadOnlyList<TrayMenuItem> items,
        Action<int> onCommand);

    void OnSystemThemeChanged();
}

public static partial class Win32Dialogs
{
    public static void ShowInfo(string text, string caption)
    {
        _ = PInvoke.MessageBox(HWND.Null, text, caption, MESSAGEBOX_STYLE.MB_OK | MESSAGEBOX_STYLE.MB_ICONINFORMATION);
    }

    public static void ShowError(string text, string caption)
    {
        _ = PInvoke.MessageBox(HWND.Null, text, caption, MESSAGEBOX_STYLE.MB_OK | MESSAGEBOX_STYLE.MB_ICONERROR);
    }
}

public static unsafe class Win32Clipboard
{
    private const uint CfUnicodeText = 13;

    public static bool TrySetText(string text)
    {
        if (!PInvoke.OpenClipboard(HWND.Null))
        {
            return false;
        }

        try
        {
            if (!PInvoke.EmptyClipboard())
            {
                return false;
            }

            nuint byteCount = (nuint)((text.Length + 1) * sizeof(char));
            HGLOBAL hGlobal = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, byteCount);
            if (hGlobal.IsNull)
            {
                return false;
            }

            void* locked = PInvoke.GlobalLock(hGlobal);
            if (locked is null)
            {
                _ = PInvoke.GlobalFree(hGlobal);
                return false;
            }

            try
            {
                var dest = new Span<char>(locked, text.Length + 1);
                text.AsSpan().CopyTo(dest);
                dest[text.Length] = '\0';
            }
            finally
            {
                _ = PInvoke.GlobalUnlock(hGlobal);
            }

            HANDLE result = PInvoke.SetClipboardData(CfUnicodeText, new HANDLE(hGlobal.Value));
            if (result.IsNull)
            {
                _ = PInvoke.GlobalFree(hGlobal);
                return false;
            }

            return true;
        }
        finally
        {
            _ = PInvoke.CloseClipboard();
        }
    }
}

public static unsafe partial class Win32IconLoader
{
    public static bool TryLoadFromIcoStream(Stream icoStream, out nint iconHandle, out int width, out int height)
    {
        iconHandle = nint.Zero;
        width = 0;
        height = 0;

        using var ms = new MemoryStream();
        icoStream.CopyTo(ms);
        ReadOnlySpan<byte> data = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        if (data.Length < 6)
        {
            return false;
        }

        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(data[0..2]);
        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(data[2..4]);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(data[4..6]);
        if (reserved != 0 || type != 1 || count == 0 || data.Length < 6 + count * 16)
        {
            return false;
        }

        int desiredCx = Math.Max(16, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXSMICON));
        int desiredCy = Math.Max(16, PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYSMICON));

        int bestOffset = -1;
        int bestSize = 0;
        int bestDiff = int.MaxValue;
        int bestW = desiredCx;
        int bestH = desiredCy;

        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> entry = data.Slice(6 + i * 16, 16);
            int w = entry[0] == 0 ? 256 : entry[0];
            int h = entry[1] == 0 ? 256 : entry[1];
            int bytesInRes = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..12]));
            int imageOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(entry[12..16]));
            if (bytesInRes <= 0 || imageOffset < 0 || imageOffset + bytesInRes > data.Length)
            {
                continue;
            }

            int diff = Math.Abs(w - desiredCx) + (w < desiredCx ? 1000 : 0);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestOffset = imageOffset;
                bestSize = bytesInRes;
                bestW = w;
                bestH = h;
            }
        }

        if (bestOffset < 0)
        {
            return false;
        }

        fixed (byte* pIconBytes = data.Slice(bestOffset, bestSize))
        {
            HICON hIcon = PInvoke.CreateIconFromResourceEx(
                pIconBytes,
                (uint)bestSize,
                fIcon: true,
                dwVer: 0x00030000,
                cxDesired: desiredCx,
                cyDesired: desiredCy,
                Flags: 0);
            if (hIcon.IsNull)
            {
                return false;
            }

            iconHandle = (nint)hIcon.Value;
            width = bestW;
            height = bestH;
            return true;
        }
    }

    public static void Destroy(nint iconHandle)
    {
        if (iconHandle != nint.Zero)
        {
            _ = PInvoke.DestroyIcon(new HICON((void*)iconHandle));
        }
    }
}

public sealed unsafe partial class Win32TrayHost : IDisposable
{
    private const uint CallbackMessage = PInvoke.WM_APP + 1;
    private const uint TrayIconId = 1;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NiifInfo = 0x00000001;
    private const uint NiifWarning = 0x00000002;
    private const uint NiifError = 0x00000003;

    private static readonly Lock ActiveInstanceLock = new();
    private static readonly Dictionary<nint, Win32TrayHost> ActiveHosts = [];

    private readonly Func<IReadOnlyList<TrayMenuItem>> _menuFactory;
    private readonly Action<int> _onMenuCommand;
    private readonly ITrayContextMenuHost? _contextMenuHost;
    private readonly WNDPROC _wndProcDelegate;
    private readonly Lock _trayLock = new();
    private readonly nint _hIcon;
    private readonly string _windowClassName;
    private HWND _hwnd;
    private bool _iconAdded;
    private bool _disposed;

    public Win32TrayHost(
        string tooltip,
        nint hIcon,
        Func<IReadOnlyList<TrayMenuItem>> menuFactory,
        Action<int> onMenuCommand,
        ITrayContextMenuHost? contextMenuHost = null)
    {
        _menuFactory = menuFactory;
        _onMenuCommand = onMenuCommand;
        _contextMenuHost = contextMenuHost;
        _hIcon = hIcon;
        _windowClassName = $"WingetLocalRedirectorTray_{Guid.NewGuid():N}";
        _wndProcDelegate = WindowProc;

        using FreeLibrarySafeHandle hModule = PInvoke.GetModuleHandle((string?)null);
        fixed (char* classPtr = _windowClassName)
        {
            WNDCLASSEXW wndClass = new()
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _wndProcDelegate,
                hInstance = new HINSTANCE(hModule.DangerousGetHandle()),
                hIcon = new HICON((void*)hIcon),
                lpszClassName = new PCWSTR(classPtr),
            };
            ushort atom = PInvoke.RegisterClassEx(in wndClass);
            if (atom == 0)
            {
                throw new InvalidOperationException($"RegisterClassEx failed ({Marshal.GetLastWin32Error()}).");
            }
        }

        // Top-level invisible window so shell/tray broadcast notifications and TrackPopupMenuEx work reliably.
        _hwnd = PInvoke.CreateWindowEx(
            0,
            _windowClassName,
            "WinGet Local Redirector",
            0,
            0,
            0,
            0,
            0,
            HWND.Null,
            hMenu: null,
            hInstance: hModule,
            lpParam: null);

        if (_hwnd.IsNull)
        {
            throw new InvalidOperationException($"CreateWindowEx failed ({Marshal.GetLastWin32Error()}).");
        }

        lock (ActiveInstanceLock)
        {
            ActiveHosts[(nint)_hwnd.Value] = this;
        }

        AddTrayIcon(tooltip);
    }

    public nint WindowHandle => (nint)_hwnd.Value;

    public void RunMessageLoop()
    {
        while (PInvoke.GetMessage(out MSG msg, HWND.Null, 0, 0) > 0)
        {
            if (_contextMenuHost?.PreTranslateMessage((nint)(&msg)) == true)
            {
                continue;
            }

            _ = PInvoke.TranslateMessage(in msg);
            _ = PInvoke.DispatchMessage(in msg);
        }
    }

    public void RequestExit()
    {
        HWND hwnd = _hwnd;
        if (!hwnd.IsNull)
        {
            _ = PInvoke.PostMessage(hwnd, PInvoke.WM_CLOSE, 0, 0);
        }
    }

    public void UpdateTooltip(string tooltip)
    {
        lock (_trayLock)
        {
            if (!_iconAdded || _hwnd.IsNull)
            {
                return;
            }

            NotifyIconDataW nid = CreateBaseIconData((nint)_hwnd.Value);
            nid.uFlags = NifTip;
            CopyTruncated(tooltip, nid.szTip, 128);
            _ = Shell_NotifyIconW(NimModify, ref nid);
        }
    }

    public void ShowBalloonTip(string title, string message, TrayBalloonSeverity severity)
    {
        lock (_trayLock)
        {
            if (!_iconAdded || _hwnd.IsNull)
            {
                return;
            }

            NotifyIconDataW nid = CreateBaseIconData((nint)_hwnd.Value);
            nid.uFlags = NifInfo;
            nid.dwInfoFlags = severity switch
            {
                TrayBalloonSeverity.Error => NiifError,
                TrayBalloonSeverity.Warning => NiifWarning,
                _ => NiifInfo,
            };
            CopyTruncated(title, nid.szInfoTitle, 64);
            CopyTruncated(message, nid.szInfo, 256);
            _ = Shell_NotifyIconW(NimModify, ref nid);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        RemoveTrayIcon();
        _contextMenuHost?.Dispose();

        HWND hwnd = _hwnd;
        _hwnd = HWND.Null;
        if (!hwnd.IsNull)
        {
            lock (ActiveInstanceLock)
            {
                ActiveHosts.Remove((nint)hwnd.Value);
            }
            _ = PInvoke.DestroyWindow(hwnd);
        }
    }

    private void AddTrayIcon(string tooltip)
    {
        lock (_trayLock)
        {
            NotifyIconDataW nid = CreateBaseIconData((nint)_hwnd.Value);
            nid.uFlags = NifMessage | NifIcon | NifTip;
            nid.uCallbackMessage = CallbackMessage;
            nid.hIcon = _hIcon;
            CopyTruncated(tooltip, nid.szTip, 128);
            _iconAdded = Shell_NotifyIconW(NimAdd, ref nid);
        }
    }

    private void RemoveTrayIcon()
    {
        lock (_trayLock)
        {
            if (!_iconAdded || _hwnd.IsNull)
            {
                return;
            }

            NotifyIconDataW nid = CreateBaseIconData((nint)_hwnd.Value);
            _ = Shell_NotifyIconW(NimDelete, ref nid);
            _iconAdded = false;
        }
    }

    private void ShowContextMenu()
    {
        IReadOnlyList<TrayMenuItem> items = _menuFactory();
        _ = PInvoke.GetCursorPos(out System.Drawing.Point pt);

        if (_contextMenuHost is not null
            && _contextMenuHost.TryShowContextMenu((nint)_hwnd.Value, pt.X, pt.Y, items, _onMenuCommand))
        {
            return;
        }

        HMENU rawMenu = PInvoke.CreatePopupMenu();
        if (rawMenu.IsNull)
        {
            return;
        }

        using var hMenu = new DestroyMenuSafeHandle((nint)rawMenu.Value, ownsHandle: true);
        foreach (TrayMenuItem item in items)
        {
            if (item.IsSeparator || item.Kind == TrayMenuItemKind.Separator)
            {
                _ = PInvoke.AppendMenu(hMenu, MENU_ITEM_FLAGS.MF_SEPARATOR, 0, (string?)null);
                continue;
            }

            MENU_ITEM_FLAGS flags = MENU_ITEM_FLAGS.MF_STRING;
            if (!item.IsEnabled)
            {
                flags |= MENU_ITEM_FLAGS.MF_GRAYED;
            }

            if (item.IsChecked)
            {
                flags |= MENU_ITEM_FLAGS.MF_CHECKED;
            }

            _ = PInvoke.AppendMenu(hMenu, flags, (nuint)item.Id, item.Text);
        }

        _ = PInvoke.SetForegroundWindow(_hwnd);

        TRACK_POPUP_MENU_FLAGS tpmFlags = TRACK_POPUP_MENU_FLAGS.TPM_RETURNCMD
            | TRACK_POPUP_MENU_FLAGS.TPM_RIGHTBUTTON
            | TRACK_POPUP_MENU_FLAGS.TPM_NONOTIFY;
        BOOL cmd = PInvoke.TrackPopupMenuEx(hMenu, (uint)tpmFlags, pt.X, pt.Y, _hwnd, null);
        if (cmd.Value > 0)
        {
            _onMenuCommand(cmd.Value);
        }
    }

    private static LRESULT WindowProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (msg == CallbackMessage)
        {
            uint mouseMsg = unchecked((uint)lParam.Value) & 0xFFFF;
            if (mouseMsg is PInvoke.WM_RBUTTONUP or PInvoke.WM_CONTEXTMENU or PInvoke.WM_LBUTTONDBLCLK)
            {
                Win32TrayHost? host;
                lock (ActiveInstanceLock)
                {
                    ActiveHosts.TryGetValue((nint)hwnd.Value, out host);
                }

                host?.ShowContextMenu();
                return new LRESULT(0);
            }
        }
        else if (msg is PInvoke.WM_SETTINGCHANGE or PInvoke.WM_THEMECHANGED)
        {
            Win32TrayHost? host;
            lock (ActiveInstanceLock)
            {
                ActiveHosts.TryGetValue((nint)hwnd.Value, out host);
            }

            host?._contextMenuHost?.OnSystemThemeChanged();
            return new LRESULT(0);
        }
        else if (msg == PInvoke.WM_CLOSE)
        {
            _ = PInvoke.DestroyWindow(hwnd);
            return new LRESULT(0);
        }
        else if (msg == PInvoke.WM_DESTROY)
        {
            PInvoke.PostQuitMessage(0);
            return new LRESULT(0);
        }

        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static NotifyIconDataW CreateBaseIconData(nint hwnd) => new()
    {
        cbSize = (uint)sizeof(NotifyIconDataW),
        hWnd = hwnd,
        uID = TrayIconId,
    };

    private static void CopyTruncated(string source, char* dest, int capacity)
    {
        int len = Math.Min(source.Length, capacity - 1);
        source.AsSpan(0, len).CopyTo(new Span<char>(dest, capacity));
        dest[len] = '\0';
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconDataW lpData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconDataW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uTimeoutOrVersion;
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }
}
