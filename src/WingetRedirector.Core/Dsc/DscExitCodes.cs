namespace WingetRedirector.Core.Dsc;

public static class DscExitCodes
{
    public const int Success = 0;
    public const int GeneralError = 1;
    public const int InvalidInput = 2;
    public const int ValidationFailed = 3;
    public const int IoError = 4;
}

public sealed class DscException : Exception
{
    public int ExitCode { get; }

    public DscException(int exitCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ExitCode = exitCode;
    }
}
