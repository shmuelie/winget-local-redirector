using System.Text.Json.Nodes;
using WingetRedirector.Core;
using Xunit;

namespace WingetRedirector.Tests;

public sealed class WinGetSourceRegistrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;

    public WinGetSourceRegistrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "wlr-src-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, "appsettings.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void BuildAddArguments_AndRedaction_HandleOptionalFlagsAndHideHeaderSecret()
    {
        var req = new WinGetSourceRegistrationRequest(
            Name: "Local.AdoRedirector",
            Url: "https://localhost:50443",
            HeaderSecret: "super-secret-token",
            Explicit: true,
            TrustLevel: "trusted",
            AcceptSourceAgreements: true);

        IReadOnlyList<string> args = WinGetSourceManager.BuildAddArguments(req);
        Assert.Equal(
            [
                "source", "add",
                "-n", "Local.AdoRedirector",
                "-a", "https://localhost:50443",
                "-t", "Microsoft.Rest",
                "--disable-interactivity",
                "--accept-source-agreements",
                "--header", "super-secret-token",
                "--explicit",
                "--trust-level", "trusted",
            ],
            args);

        string redacted = WinGetSourceManager.FormatRedactedCommand(args);
        Assert.DoesNotContain("super-secret-token", redacted, StringComparison.Ordinal);
        Assert.Contains("--header ***", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void QuoteWindowsArgument_EscapesSpacesQuotesAndTrailingBackslashes()
    {
        Assert.Equal("simple", WindowsExternalProcessRunner.QuoteWindowsArgument("simple"));
        Assert.Equal("\"\"", WindowsExternalProcessRunner.QuoteWindowsArgument(string.Empty));
        Assert.Equal("\"has space\"", WindowsExternalProcessRunner.QuoteWindowsArgument("has space"));
        Assert.Equal("\"a \\\"quote\\\" here\\\\\"", WindowsExternalProcessRunner.QuoteWindowsArgument("a \"quote\" here\\"));
    }

    [Fact]
    public async Task SourceManager_AddStatusRemove_HandlesIdempotencyForceAndElevation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var runner = new FakeProcessRunner { Elevated = false };
        var manager = new WinGetSourceManager(runner);

        // 1. Not elevated and allowElevationPrompt=false -> ElevationRequired on admin error.
        runner.NextWriteExitCode = -1978335189; // APPINSTALLER_CLI_ERROR_SOURCE_ADD_REQUIRES_ADMIN
        runner.NextWriteStderr = "This operation requires administrator privileges.";
        WinGetSourceOperationResult needAdmin = await manager.AddSourceAsync(
            new WinGetSourceRegistrationRequest("Local.AdoRedirector", "https://localhost:50443"),
            allowElevationPrompt: false,
            cancellationToken: ct);
        Assert.Equal(WinGetSourceOperationStatus.ElevationRequired, needAdmin.Status);
        Assert.False(runner.LastElevate);

        // 2. UAC prompt cancelled by user.
        runner.NextCancelled = true;
        WinGetSourceOperationResult cancelled = await manager.AddSourceAsync(
            new WinGetSourceRegistrationRequest("Local.AdoRedirector", "https://localhost:50443"),
            allowElevationPrompt: true,
            cancellationToken: ct);
        Assert.Equal(WinGetSourceOperationStatus.Cancelled, cancelled.Status);
        Assert.True(runner.LastElevate);

        // 3. Elevated add succeeds.
        runner.NextCancelled = false;
        runner.NextWriteExitCode = 0;
        runner.NextWriteStderr = string.Empty;
        WinGetSourceOperationResult added = await manager.AddSourceAsync(
            new WinGetSourceRegistrationRequest("Local.AdoRedirector", "https://localhost:50443", HeaderSecret: "my-secret"),
            allowElevationPrompt: true,
            cancellationToken: ct);
        Assert.Equal(WinGetSourceOperationStatus.Succeeded, added.Status);
        Assert.True(runner.LastElevate);
        Assert.Contains("my-secret", runner.LastArguments);

        // 4. Adding same source/URL again is idempotent (AlreadyRegistered without calling winget add).
        int callsBefore = runner.WriteCallCount;
        WinGetSourceOperationResult dup = await manager.AddSourceAsync(
            new WinGetSourceRegistrationRequest("Local.AdoRedirector", "https://localhost:50443/"),
            allowElevationPrompt: true,
            cancellationToken: ct);
        Assert.Equal(WinGetSourceOperationStatus.AlreadyRegistered, dup.Status);
        Assert.Equal(callsBefore, runner.WriteCallCount);

        // 5. Different URL fails without --force, succeeds with --force (remove then add).
        WinGetSourceOperationResult mismatch = await manager.AddSourceAsync(
            new WinGetSourceRegistrationRequest("Local.AdoRedirector", "https://localhost:51443"),
            allowElevationPrompt: true,
            forceReplace: false,
            cancellationToken: ct);
        Assert.Equal(WinGetSourceOperationStatus.Failed, mismatch.Status);

        WinGetSourceOperationResult replaced = await manager.AddSourceAsync(
            new WinGetSourceRegistrationRequest("Local.AdoRedirector", "https://localhost:51443"),
            allowElevationPrompt: true,
            forceReplace: true,
            cancellationToken: ct);
        Assert.Equal(WinGetSourceOperationStatus.Succeeded, replaced.Status);
        WinGetSourceStatusOutput status = await manager.GetStatusAsync("Local.AdoRedirector", "https://localhost:51443", ct);
        Assert.True(status.Registered);
        Assert.True(status.UrlMatches);

        // 6. Remove succeeds and second remove returns NotRegistered.
        WinGetSourceOperationResult removed = await manager.RemoveSourceAsync("Local.AdoRedirector", allowElevationPrompt: true, ct);
        Assert.Equal(WinGetSourceOperationStatus.Succeeded, removed.Status);

        WinGetSourceOperationResult removedAgain = await manager.RemoveSourceAsync("Local.AdoRedirector", allowElevationPrompt: true, ct);
        Assert.Equal(WinGetSourceOperationStatus.NotRegistered, removedAgain.Status);
    }

    [Fact]
    public async Task SourceCommandRunner_UsesConfigDefaults_EmitsStatusJson_AndNeverLeaksSecret()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        File.WriteAllText(_configPath, """
            {
              "Redirector": {
                "SourceIdentifier": "Contoso.LocalFeed",
                "Port": 52443,
                "CallerHeaderSecret": "top-secret-header-value"
              }
            }
            """);

        var runner = new FakeProcessRunner { Elevated = true };

        // Status before registration returns exit code 1 with valid JSON.
        (int st1Exit, string st1Out, string st1Err) = await RunCliAsync(
            ["status", "--config", _configPath, "--json"], runner, ct);
        Assert.Equal(1, st1Exit);
        Assert.Equal(string.Empty, st1Err);
        JsonObject st1Json = JsonNode.Parse(st1Out)!.AsObject();
        Assert.Equal("Contoso.LocalFeed", st1Json["Name"]!.GetValue<string>());
        Assert.Equal("https://localhost:52443", st1Json["ExpectedUrl"]!.GetValue<string>());
        Assert.False(st1Json["Registered"]!.GetValue<bool>());

        // Add passes --header secret to winget but does not echo it to stdout/stderr.
        (int addExit, string addOut, string addErr) = await RunCliAsync(
            ["add", "--config", _configPath], runner, ct);
        Assert.Equal(0, addExit);
        Assert.Equal(string.Empty, addErr);
        Assert.DoesNotContain("top-secret-header-value", addOut, StringComparison.Ordinal);
        Assert.Contains("--header", runner.LastArguments);
        Assert.Contains("top-secret-header-value", runner.LastArguments);

        // Status after registration returns exit code 0.
        (int st2Exit, string st2Out, _) = await RunCliAsync(
            ["status", "--config", _configPath, "--json"], runner, ct);
        Assert.Equal(0, st2Exit);
        JsonObject st2Json = JsonNode.Parse(st2Out)!.AsObject();
        Assert.True(st2Json["Registered"]!.GetValue<bool>());
        Assert.True(st2Json["UrlMatches"]!.GetValue<bool>());

        // Remove unregisters cleanly.
        (int remExit, string remOut, string remErr) = await RunCliAsync(
            ["remove", "--config", _configPath], runner, ct);
        Assert.Equal(0, remExit);
        Assert.Equal(string.Empty, remErr);
        Assert.Contains("Removed WinGet source 'Contoso.LocalFeed'", remOut, StringComparison.Ordinal);
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(
        string[] args,
        IExternalProcessRunner runner,
        CancellationToken ct)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = await SourceCommandRunner.RunAsync(args, _configPath, stdout, stderr, runner, ct);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private sealed class FakeProcessRunner : IExternalProcessRunner
    {
        private readonly List<WinGetRegisteredSource> _sources =
        [
            new("winget", "https://cdn.winget.microsoft.com/cache", "Microsoft.PreIndexed.Package", false, "winget"),
        ];

        public bool Elevated { get; set; }
        public bool NextCancelled { get; set; }
        public int NextWriteExitCode { get; set; }
        public string NextWriteStderr { get; set; } = string.Empty;
        public bool LastElevate { get; private set; }
        public IReadOnlyList<string> LastArguments { get; private set; } = [];
        public int WriteCallCount { get; private set; }

        public bool IsElevated() => Elevated;

        public Task<ProcessRunResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            bool elevate,
            CancellationToken cancellationToken = default)
        {
            LastElevate = elevate;
            LastArguments = arguments;

            if (arguments.Count >= 2 && arguments[0] == "source" && arguments[1] == "export")
            {
                string ndjson = string.Join(
                    Environment.NewLine,
                    _sources.Select(s =>
                        $$"""{"Arg":"{{s.Arg}}","Data":"","Explicit":{{s.Explicit.ToString().ToLowerInvariant()}},"Identifier":"{{s.Identifier}}","Name":"{{s.Name}}","Type":"{{s.Type}}"}"""));
                return Task.FromResult(new ProcessRunResult(0, ndjson, string.Empty));
            }

            WriteCallCount++;
            if (NextCancelled)
            {
                return Task.FromResult(new ProcessRunResult(1223, string.Empty, "Cancelled", Cancelled: true));
            }

            if (NextWriteExitCode != 0)
            {
                return Task.FromResult(new ProcessRunResult(NextWriteExitCode, string.Empty, NextWriteStderr));
            }

            if (arguments.Count >= 2 && arguments[0] == "source" && arguments[1] == "add")
            {
                string name = ReadArg(arguments, "-n");
                string url = ReadArg(arguments, "-a");
                string type = ReadArg(arguments, "-t");
                bool isExplicit = arguments.Contains("--explicit");
                _sources.RemoveAll(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
                _sources.Add(new WinGetRegisteredSource(name, url, type, isExplicit, name));
                return Task.FromResult(new ProcessRunResult(0, "Done", string.Empty));
            }

            if (arguments.Count >= 2 && arguments[0] == "source" && arguments[1] == "remove")
            {
                string name = ReadArg(arguments, "-n");
                _sources.RemoveAll(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
                return Task.FromResult(new ProcessRunResult(0, "Done", string.Empty));
            }

            return Task.FromResult(new ProcessRunResult(1, string.Empty, "Unexpected command"));
        }

        private static string ReadArg(IReadOnlyList<string> args, string flag)
        {
            for (int i = 0; i < args.Count - 1; i++)
            {
                if (args[i] == flag)
                {
                    return args[i + 1];
                }
            }

            return string.Empty;
        }
    }
}
