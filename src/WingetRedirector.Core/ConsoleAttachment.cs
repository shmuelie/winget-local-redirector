using Windows.Win32;
using Windows.Win32.Foundation;

namespace WingetRedirector.Core;

public static class ConsoleAttachment
{
    public static bool TryAttach(bool allowAlloc)
    {
        bool attached = PInvoke.GetConsoleWindow() != HWND.Null
            || PInvoke.AttachConsole(PInvoke.ATTACH_PARENT_PROCESS)
            || (allowAlloc && PInvoke.AllocConsole());

        if (!attached)
        {
            return Console.IsOutputRedirected || Console.IsErrorRedirected;
        }

        if (!Console.IsOutputRedirected)
        {
            Stream stdOut = Console.OpenStandardOutput();
            if (stdOut != Stream.Null)
            {
                Console.SetOut(new StreamWriter(stdOut) { AutoFlush = true });
            }
        }

        if (!Console.IsErrorRedirected)
        {
            Stream stdErr = Console.OpenStandardError();
            if (stdErr != Stream.Null)
            {
                Console.SetError(new StreamWriter(stdErr) { AutoFlush = true });
            }
        }

        return true;
    }
}
