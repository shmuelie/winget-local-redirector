using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Broker;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace WingetRedirector.Core.Ado;

internal sealed class ConsoleParentWindowProvider : IParentWindowProvider
{
    public unsafe nint GetParentWindowHandle()
    {
        HWND console = PInvoke.GetConsoleWindow();
        if (console.IsNull)
        {
            return nint.Zero;
        }

        HWND root = PInvoke.GetAncestor(console, GET_ANCESTOR_FLAGS.GA_ROOTOWNER);
        return (nint)(root.IsNull ? console.Value : root.Value);
    }
}

internal sealed class BrokerAdoTokenProvider(
    IParentWindowProvider windowProvider,
    ILogger<BrokerAdoTokenProvider> logger) : IAdoTokenProvider
{
    // Azure DevOps first-party Visual Studio/ADO client ID and resource scope (matches VssAadSettings).
    private const string AdoClientId = "872cd9fa-d31f-45e0-9eab-6e460a02d1f1";
    private static readonly string[] AdoScopes = ["499b84ac-1321-427f-aa17-267ca6975798/.default"];

    private readonly ConcurrentDictionary<string, IPublicClientApplication> _apps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AuthenticationResult> _cachedResults = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<string> GetAccessTokenAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        string key = NormalizeTenant(tenantId);
        if (_cachedResults.TryGetValue(key, out AuthenticationResult? cached)
            && cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(2))
        {
            return cached.AccessToken;
        }

        SemaphoreSlim gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedResults.TryGetValue(key, out cached)
                && cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(2))
            {
                return cached.AccessToken;
            }

            IPublicClientApplication app = GetOrCreateApp(key);
            AuthenticationResult result;
            try
            {
                result = await app
                    .AcquireTokenSilent(AdoScopes, PublicClientApplication.OperatingSystemAccount)
                    .ExecuteAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (MsalUiRequiredException ex)
            {
                logger.LogInformation(ex, "Silent WAM token acquisition required interaction for tenant {TenantId}.", key);
                result = await AcquireInteractiveAsync(app, cancellationToken).ConfigureAwait(false);
            }

            _cachedResults[key] = result;
            return result.AccessToken;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string> InteractiveSignInAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        string key = NormalizeTenant(tenantId);
        SemaphoreSlim gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IPublicClientApplication app = GetOrCreateApp(key);
            AuthenticationResult result = await AcquireInteractiveAsync(app, cancellationToken).ConfigureAwait(false);
            _cachedResults[key] = result;
            return result.AccessToken;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Invalidate(string tenantId)
    {
        string key = NormalizeTenant(tenantId);
        _cachedResults.TryRemove(key, out _);
    }

    private Task<AuthenticationResult> AcquireInteractiveAsync(IPublicClientApplication app, CancellationToken cancellationToken)
    {
        AcquireTokenInteractiveParameterBuilder builder = app.AcquireTokenInteractive(AdoScopes);
        nint hwnd = windowProvider.GetParentWindowHandle();
        if (hwnd != nint.Zero)
        {
            builder = builder.WithParentActivityOrWindow(hwnd);
        }

        return builder.ExecuteAsync(cancellationToken);
    }

    private IPublicClientApplication GetOrCreateApp(string tenantId)
    {
        return _apps.GetOrAdd(tenantId, static key =>
        {
            PublicClientApplicationBuilder builder = PublicClientApplicationBuilder
                .Create(AdoClientId)
                .WithBroker(new BrokerOptions(BrokerOptions.OperatingSystems.Windows)
                {
                    ListOperatingSystemAccounts = true,
                    Title = "WinGet Local Redirector",
                })
                .WithRedirectUri("https://login.microsoftonline.com/common/oauth2/nativeclient");

            if (string.Equals(key, "organizations", StringComparison.OrdinalIgnoreCase))
            {
                builder = builder.WithAuthority(AzureCloudInstance.AzurePublic, AadAuthorityAudience.AzureAdMultipleOrgs);
            }
            else
            {
                builder = builder
                    .WithTenantId(key)
                    .WithAuthority(AzureCloudInstance.AzurePublic, AadAuthorityAudience.AzureAdMyOrg);
            }

            return builder.Build();
        });
    }

    private static string NormalizeTenant(string? tenantId)
        => string.IsNullOrWhiteSpace(tenantId) ? "organizations" : tenantId.Trim();
}
