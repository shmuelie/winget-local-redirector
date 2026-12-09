using WingetRedirector.Core.Ado;

namespace WingetRedirector.Server;

internal sealed class TrayParentWindowProvider : IParentWindowProvider
{
    private nint _hwnd;

    public void SetWindowHandle(nint hwnd) => Volatile.Write(ref _hwnd, hwnd);

    public nint GetParentWindowHandle() => Volatile.Read(ref _hwnd);
}
