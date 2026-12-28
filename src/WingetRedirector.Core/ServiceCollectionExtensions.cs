using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using WingetRedirector.Core.Ado;
using WingetRedirector.Core.Cache;
using WingetRedirector.Core.Catalog;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.GitHub;
using WingetRedirector.Core.Inspection;

namespace WingetRedirector.Core;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddWingetRedirectorCore(this IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<RedirectorOptions>, RedirectorOptionsValidator>();
        services.TryAddSingleton<IParentWindowProvider, ConsoleParentWindowProvider>();
        services.TryAddSingleton<IStartupTaskService, WindowsStartupTaskService>();
        services.TryAddSingleton<ISettingsUriLauncher, ShellSettingsUriLauncher>();
        services.AddSingleton<IAdoTokenProvider, BrokerAdoTokenProvider>();
        services.AddSingleton<IAdoArtifactClient, AdoArtifactClient>();
        services.AddSingleton<IAdoFeedClient, AdoFeedClient>();
        services.AddSingleton<IGitHubTokenProvider, GitHubTokenProvider>();
        services.AddSingleton<IGitHubReleasesClient, GitHubReleasesClient>();
        services.AddSingleton<IMetadataCache, JsonFileMetadataCache>();
        services.AddSingleton<CompositeInstallerInspector>();
        services.AddSingleton<FeedCatalogService>();
        services.AddSingleton<GitHubCatalogService>();
        services.AddSingleton<ICatalogService, CatalogService>();
        return services;
    }
}
