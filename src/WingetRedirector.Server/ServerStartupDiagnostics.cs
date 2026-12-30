using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;

namespace WingetRedirector.Server;

internal sealed record StartupErrorInfo(
    string ShortStatus,
    string DetailedMessage,
    bool IsPortBindFailure);

internal static class ServerStartupDiagnostics
{
    internal static StartupErrorInfo Classify(Exception exception, int configuredPort)
    {
        SocketException? socketEx = FindException<SocketException>(exception);
        if (socketEx is not null)
        {
            return socketEx.SocketErrorCode switch
            {
                SocketError.AccessDenied => new StartupErrorInfo(
                    ShortStatus: $"Port {configuredPort} blocked by Windows",
                    DetailedMessage: $"Could not bind localhost HTTPS port {configuredPort} (SocketException 10013 / WSAEACCES). Port {configuredPort} may fall inside a Windows excluded TCP port range (Hyper-V, WSL2, Docker, or WinNAT). Run 'netsh interface ipv4 show excludedportrange protocol=tcp' to inspect excluded ranges, or set a different Redirector:Port below 49152 in appsettings.json.",
                    IsPortBindFailure: true),
                SocketError.AddressAlreadyInUse => new StartupErrorInfo(
                    ShortStatus: $"Port {configuredPort} already in use",
                    DetailedMessage: $"Could not bind localhost HTTPS port {configuredPort} (SocketException 10048 / WSAEADDRINUSE). Another process is already listening on port {configuredPort}. Stop the conflicting process or set a different Redirector:Port in appsettings.json.",
                    IsPortBindFailure: true),
                _ => new StartupErrorInfo(
                    ShortStatus: $"Port {configuredPort} bind failed ({(int)socketEx.SocketErrorCode})",
                    DetailedMessage: $"Could not bind localhost HTTPS port {configuredPort} (SocketException {(int)socketEx.SocketErrorCode}): {socketEx.Message} Check Redirector:Port in appsettings.json.",
                    IsPortBindFailure: true),
            };
        }

        if (FindException<AddressInUseException>(exception) is not null)
        {
            return new StartupErrorInfo(
                ShortStatus: $"Port {configuredPort} already in use",
                DetailedMessage: $"Could not bind localhost HTTPS port {configuredPort}: another process is already listening on port {configuredPort}. Stop the conflicting process or set a different Redirector:Port in appsettings.json.",
                IsPortBindFailure: true);
        }

        return new StartupErrorInfo(
            ShortStatus: "Server failed to start",
            DetailedMessage: $"Server failed to start on port {configuredPort}: {exception.Message}",
            IsPortBindFailure: false);
    }

    private static T? FindException<T>(Exception root) where T : Exception
    {
        Queue<Exception> queue = new();
        HashSet<Exception> visited = new(ReferenceEqualityComparer.Instance);
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            Exception current = queue.Dequeue();
            if (!visited.Add(current))
            {
                continue;
            }

            if (current is T match)
            {
                return match;
            }

            if (current is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                {
                    queue.Enqueue(inner);
                }
            }
            else if (current.InnerException is not null)
            {
                queue.Enqueue(current.InnerException);
            }
        }

        return null;
    }
}
