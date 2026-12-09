using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace WingetRedirector.Server;

internal sealed class SimpleFileLoggerProvider : ILoggerProvider
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private readonly string _logPath;
    private readonly Lock _writeLock = new();
    private readonly ConcurrentDictionary<string, SimpleFileLogger> _loggers = new(StringComparer.Ordinal);
    private int _reportedWriteFailure;

    public SimpleFileLoggerProvider(string logPath)
    {
        _logPath = logPath;
    }

    public ILogger CreateLogger(string categoryName)
        => _loggers.GetOrAdd(categoryName, name => new SimpleFileLogger(name, WriteLine));

    public void Dispose() => _loggers.Clear();

    private void WriteLine(string line)
    {
        lock (_writeLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (File.Exists(_logPath) && new FileInfo(_logPath).Length > MaxBytes)
                {
                    File.Move(_logPath, _logPath + ".1", overwrite: true);
                }

                File.AppendAllText(_logPath, line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (Interlocked.Exchange(ref _reportedWriteFailure, 1) == 0)
                {
                    Console.Error.WriteLine($"SimpleFileLoggerProvider failed writing '{_logPath}': {ex.Message}");
                    System.Diagnostics.Debug.WriteLine($"SimpleFileLoggerProvider failed writing '{_logPath}': {ex}");
                }
            }
        }
    }

    private sealed class SimpleFileLogger(string categoryName, Action<string> writeLine) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            string message = formatter(state, exception);
            string line = $"{DateTimeOffset.UtcNow:O} [{logLevel}] {categoryName}: {message}";
            if (exception is not null)
            {
                line += Environment.NewLine + exception;
            }
            writeLine(line);
        }
    }
}
