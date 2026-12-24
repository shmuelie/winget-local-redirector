using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace WingetRedirector.Tray;

public static partial class Program
{
    private const uint MbOk = 0x00000000;
    private const uint MbIconError = 0x00000010;
    private const uint CreateNoWindow = 0x08000000;
    private static readonly nint DpiAwarenessContextPerMonitorAwareV2 = new(-4);
    private const string ServerExecutableName = "WingetRedirector.Server.exe";

    [STAThread]
    public static int Main(string[] args)
    {
        _ = SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);

        string? launcherDir = Path.GetDirectoryName(Environment.ProcessPath);
        string? serverPath = ResolveServerExecutablePath(launcherDir);
        if (serverPath is null)
        {
            _ = MessageBoxW(
                nint.Zero,
                $"Could not find {ServerExecutableName} next to WingetRedirector.Tray.exe.",
                "WinGet Local Redirector",
                MbOk | MbIconError);
            return 1;
        }

        try
        {
            StartDetachedServer(serverPath, BuildTrayArguments(args));
            return 0;
        }
        catch (Exception ex)
        {
            _ = MessageBoxW(
                nint.Zero,
                $"Failed to launch WinGet Local Redirector:\n\n{ex.Message}",
                "WinGet Local Redirector",
                MbOk | MbIconError);
            return 1;
        }
    }

    internal static string? ResolveServerExecutablePath(string? launcherDirectory)
    {
        if (string.IsNullOrWhiteSpace(launcherDirectory))
        {
            return null;
        }

        string candidate = Path.Combine(launcherDirectory, ServerExecutableName);
        return File.Exists(candidate) ? candidate : null;
    }

    internal static IReadOnlyList<string> BuildTrayArguments(string[] args)
    {
        List<string> result = ["--tray"];
        foreach (string arg in args)
        {
            if (!arg.Equals("--tray", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(arg);
            }
        }

        return result;
    }

    private static unsafe void StartDetachedServer(string serverPath, IReadOnlyList<string> arguments)
    {
        string commandLine = BuildCommandLine(serverPath, arguments);
        char[] cmdBuffer = new char[commandLine.Length + 1];
        commandLine.CopyTo(0, cmdBuffer, 0, commandLine.Length);

        var startupInfo = new StartupInfoW
        {
            cb = (uint)sizeof(StartupInfoW),
        };

        bool created;
        ProcessInformation processInfo;
        fixed (char* appPtr = serverPath)
        fixed (char* cmdPtr = cmdBuffer)
        {
            created = CreateProcessW(
                appPtr,
                cmdPtr,
                nint.Zero,
                nint.Zero,
                bInheritHandles: false,
                CreateNoWindow,
                nint.Zero,
                null,
                ref startupInfo,
                out processInfo);
        }

        if (!created)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        if (processInfo.hThread != nint.Zero)
        {
            _ = CloseHandle(processInfo.hThread);
        }

        if (processInfo.hProcess != nint.Zero)
        {
            _ = CloseHandle(processInfo.hProcess);
        }
    }

    private static string BuildCommandLine(string executablePath, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        AppendQuotedArgument(sb, executablePath);
        foreach (string arg in arguments)
        {
            sb.Append(' ');
            AppendQuotedArgument(sb, arg);
        }

        return sb.ToString();
    }

    private static void AppendQuotedArgument(StringBuilder sb, string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            sb.Append(argument);
            return;
        }

        sb.Append('"');
        int backslashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }

                sb.Append(c);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessDpiAwarenessContext(nint value);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint hWnd, string text, string caption, uint type);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessW(
        char* lpApplicationName,
        char* lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfoW lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoW
    {
        public uint cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }
}
