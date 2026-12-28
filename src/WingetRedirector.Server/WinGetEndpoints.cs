using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using WingetRedirector.Core.Catalog;
using WingetRedirector.Core.Configuration;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Server;

public static class WinGetEndpoints
{
    private const string WinGetCustomHeader = "Windows-Package-Manager";

    public static IEndpointRouteBuilder MapWinGetSourceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/information", (ICatalogService catalog) =>
        {
            InformationResponseData info = catalog.GetInformation();
            return Results.Ok(new ApiResponse<InformationResponseData> { Data = info });
        });

        endpoints.MapPost("/manifestSearch", async (
            [FromBody] ManifestSearchRequestDto request,
            HttpContext httpContext,
            IOptionsMonitor<RedirectorOptions> options,
            ICatalogService catalog,
            CancellationToken cancellationToken) =>
        {
            if (!IsCallerAuthorized(httpContext, options.CurrentValue.CallerHeaderSecret))
            {
                return Results.Unauthorized();
            }

            ManifestSearchResultDto result = await catalog.SearchAsync(request, cancellationToken).ConfigureAwait(false);
            return result.Data.Count == 0 ? Results.NoContent() : Results.Ok(result);
        });

        endpoints.MapGet("/packageManifests/{packageIdentifier}", async (
            string packageIdentifier,
            [FromQuery(Name = "Version")] string? version,
            [FromQuery(Name = "Channel")] string? channel,
            HttpContext httpContext,
            IOptionsMonitor<RedirectorOptions> options,
            ICatalogService catalog,
            CancellationToken cancellationToken) =>
        {
            if (!IsCallerAuthorized(httpContext, options.CurrentValue.CallerHeaderSecret))
            {
                return Results.Unauthorized();
            }

            HttpRequest httpRequest = httpContext.Request;
            string baseUrl = $"{httpRequest.Scheme}://{httpRequest.Host}{httpRequest.PathBase}";
            string? contractVersion = httpRequest.Headers["Version"].FirstOrDefault();
            ManifestSingleResponseDto? manifest = await catalog
                .GetManifestAsync(packageIdentifier, version, channel, baseUrl, cancellationToken, contractVersion)
                .ConfigureAwait(false);

            if (manifest is null)
            {
                return Results.NoContent();
            }

            return Results.Ok(manifest);
        });

        endpoints.MapMethods(
            "/artifacts/{packageIdentifier}/{buildId:int}/{installerKey}",
            [HttpMethods.Get, HttpMethods.Head],
            async (
            string packageIdentifier,
            int buildId,
            string installerKey,
            [FromQuery(Name = "sig")] string? sig,
            [FromQuery(Name = "exp")] string? exp,
            HttpContext httpContext,
            IOptionsMonitor<RedirectorOptions> options,
            ICatalogService catalog,
            CancellationToken cancellationToken) =>
        {
            string? secret = options.CurrentValue.CallerHeaderSecret;
            bool authorized = IsCallerAuthorized(httpContext, secret)
                || (!string.IsNullOrEmpty(secret)
                    && ArtifactUrlSignature.Verify(secret, packageIdentifier, buildId, installerKey, sig, exp));

            if (!authorized)
            {
                httpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            ArtifactDownloadPlan? plan = await catalog
                .PrepareArtifactDownloadAsync(packageIdentifier, buildId, installerKey, cancellationToken)
                .ConfigureAwait(false);

            if (plan is null)
            {
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "application/octet-stream";
            httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{plan.FileName}\"";
            if (plan.ContentLength.HasValue)
            {
                httpContext.Response.ContentLength = plan.ContentLength.Value;
            }

            if (HttpMethods.IsHead(httpContext.Request.Method))
            {
                return;
            }

            await plan.CopyToAsync(httpContext.Response.Body, cancellationToken).ConfigureAwait(false);
        });

        endpoints.MapMethods(
            "/feed-artifacts/{packageIdentifier}/{version}/{installerKey}",
            [HttpMethods.Get, HttpMethods.Head],
            async (
            string packageIdentifier,
            string version,
            string installerKey,
            [FromQuery(Name = "sig")] string? sig,
            [FromQuery(Name = "exp")] string? exp,
            HttpContext httpContext,
            IOptionsMonitor<RedirectorOptions> options,
            ICatalogService catalog,
            CancellationToken cancellationToken) =>
        {
            string? secret = options.CurrentValue.CallerHeaderSecret;
            bool authorized = IsCallerAuthorized(httpContext, secret)
                || (!string.IsNullOrEmpty(secret)
                    && ArtifactUrlSignature.VerifyFeed(secret, packageIdentifier, version, installerKey, sig, exp));

            if (!authorized)
            {
                httpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            ArtifactDownloadPlan? plan = await catalog
                .PrepareFeedArtifactDownloadAsync(packageIdentifier, version, installerKey, cancellationToken)
                .ConfigureAwait(false);

            if (plan is null)
            {
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "application/octet-stream";
            httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{plan.FileName}\"";
            if (plan.ContentLength.HasValue)
            {
                httpContext.Response.ContentLength = plan.ContentLength.Value;
            }

            if (HttpMethods.IsHead(httpContext.Request.Method))
            {
                return;
            }

            await plan.CopyToAsync(httpContext.Response.Body, cancellationToken).ConfigureAwait(false);
        });

        endpoints.MapMethods(
            "/github-artifacts/{packageIdentifier}/{releaseTag}/{installerKey}",
            [HttpMethods.Get, HttpMethods.Head],
            async (
            string packageIdentifier,
            string releaseTag,
            string installerKey,
            [FromQuery(Name = "sig")] string? sig,
            [FromQuery(Name = "exp")] string? exp,
            HttpContext httpContext,
            IOptionsMonitor<RedirectorOptions> options,
            ICatalogService catalog,
            CancellationToken cancellationToken) =>
        {
            string? secret = options.CurrentValue.CallerHeaderSecret;
            bool authorized = IsCallerAuthorized(httpContext, secret)
                || (!string.IsNullOrEmpty(secret)
                    && ArtifactUrlSignature.VerifyGitHub(secret, packageIdentifier, releaseTag, installerKey, sig, exp));

            if (!authorized)
            {
                httpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            ArtifactDownloadPlan? plan = await catalog
                .PrepareGitHubArtifactDownloadAsync(packageIdentifier, releaseTag, installerKey, cancellationToken)
                .ConfigureAwait(false);

            if (plan is null)
            {
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "application/octet-stream";
            httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{plan.FileName}\"";
            if (plan.ContentLength.HasValue)
            {
                httpContext.Response.ContentLength = plan.ContentLength.Value;
            }

            if (HttpMethods.IsHead(httpContext.Request.Method))
            {
                return;
            }

            await plan.CopyToAsync(httpContext.Response.Body, cancellationToken).ConfigureAwait(false);
        });

        endpoints.MapMethods(
            "/nuget-artifacts/{packageIdentifier}/{version}/{installerKey}",
            [HttpMethods.Get, HttpMethods.Head],
            async (
            string packageIdentifier,
            string version,
            string installerKey,
            [FromQuery(Name = "sig")] string? sig,
            [FromQuery(Name = "exp")] string? exp,
            HttpContext httpContext,
            IOptionsMonitor<RedirectorOptions> options,
            ICatalogService catalog,
            CancellationToken cancellationToken) =>
        {
            string? secret = options.CurrentValue.CallerHeaderSecret;
            bool authorized = IsCallerAuthorized(httpContext, secret)
                || (!string.IsNullOrEmpty(secret)
                    && ArtifactUrlSignature.VerifyNuGet(secret, packageIdentifier, version, installerKey, sig, exp));

            if (!authorized)
            {
                httpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            ArtifactDownloadPlan? plan = await catalog
                .PrepareNuGetArtifactDownloadAsync(packageIdentifier, version, installerKey, cancellationToken)
                .ConfigureAwait(false);

            if (plan is null)
            {
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "application/octet-stream";
            httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{plan.FileName}\"";
            if (plan.ContentLength.HasValue)
            {
                httpContext.Response.ContentLength = plan.ContentLength.Value;
            }

            if (HttpMethods.IsHead(httpContext.Request.Method))
            {
                return;
            }

            await plan.CopyToAsync(httpContext.Response.Body, cancellationToken).ConfigureAwait(false);
        });

        return endpoints;
    }

    private static bool IsCallerAuthorized(HttpContext httpContext, string? expectedSecret)
    {
        if (string.IsNullOrEmpty(expectedSecret))
        {
            return true;
        }

        if (!httpContext.Request.Headers.TryGetValue(WinGetCustomHeader, out var values))
        {
            return false;
        }

        string? provided = values.FirstOrDefault();
        if (string.IsNullOrEmpty(provided))
        {
            return false;
        }

        byte[] expectedBytes = Encoding.UTF8.GetBytes(expectedSecret);
        byte[] providedBytes = Encoding.UTF8.GetBytes(provided);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }
}
