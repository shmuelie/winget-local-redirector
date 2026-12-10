using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;

namespace WingetRedirector.Core;

public sealed class DetachedProcess : IDisposable
{
    private readonly SafeProcessHandle _handle;

    internal DetachedProcess(int processId, SafeProcessHandle handle)
    {
        ProcessId = processId;
        _handle = handle;
    }

    public int ProcessId { get; }

    public bool HasExited(out int exitCode)
    {
        if (PInvoke.WaitForSingleObject((HANDLE)_handle.DangerousGetHandle(), 0) != WAIT_EVENT.WAIT_OBJECT_0)
        {
            exitCode = 0;
            return false;
        }

        uint rawExitCode = 0;
        unsafe
        {
            _ = PInvoke.GetExitCodeProcess((HANDLE)_handle.DangerousGetHandle(), &rawExitCode);
        }

        exitCode = unchecked((int)rawExitCode);
        return true;
    }

    public void Dispose() => _handle.Dispose();
}

public static class DetachedProcessLauncher
{
    public static unsafe DetachedProcess StartNoWindow(string executablePath, IEnumerable<string> arguments)
    {
        string commandLine = BuildCommandLine(executablePath, arguments);
        // CreateProcessW may mutate lpCommandLine in place, so pass a dedicated writable char buffer.
        char[] cmdBuffer = new char[commandLine.Length + 1];
        commandLine.CopyTo(0, cmdBuffer, 0, commandLine.Length);

        STARTUPINFOW startupInfo = new()
        {
            cb = (uint)sizeof(STARTUPINFOW),
        };
        PROCESS_INFORMATION processInfo = default;

        Span<char> cmdSpan = cmdBuffer;
        bool created = PInvoke.CreateProcess(
            executablePath,
            ref cmdSpan,
            lpProcessAttributes: null,
            lpThreadAttributes: null,
            bInheritHandles: false,
            PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW,
            lpEnvironment: null,
            lpCurrentDirectory: null,
            in startupInfo,
            out processInfo);

        if (!created)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        if (processInfo.hThread != HANDLE.Null)
        {
            _ = PInvoke.CloseHandle(processInfo.hThread);
        }

        var handle = new SafeProcessHandle(processInfo.hProcess, ownsHandle: true);
        return new DetachedProcess(unchecked((int)processInfo.dwProcessId), handle);
    }

    public static string BuildCommandLine(string executablePath, IEnumerable<string> arguments)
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
}
