using Microsoft.AspNetCore.Mvc;
using WingetRedirector.Core.Catalog;
using WingetRedirector.Core.Models;

namespace WingetRedirector.Server;

public static class WinGetEndpoints
{
    public static IEndpointRouteBuilder MapWinGetSourceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/information", (ICatalogService catalog) =>
        {
            InformationResponseData info = catalog.GetInformation();
            return Results.Ok(new ApiResponse<InformationResponseData> { Data = info });
        });

        endpoints.MapPost("/manifestSearch", async (
            [FromBody] ManifestSearchRequestDto request,
            ICatalogService catalog,
            CancellationToken cancellationToken) =>
        {
            ManifestSearchResultDto result = await catalog.SearchAsync(request, cancellationToken).ConfigureAwait(false);
            return Results.Ok(result);
        });

        endpoints.MapGet("/packageManifests/{packageIdentifier}", async (
            string packageIdentifier,
            [FromQuery(Name = "Version")] string? version,
            [FromQuery(Name = "Channel")] string? channel,
            HttpRequest httpRequest,
            ICatalogService catalog,
            CancellationToken cancellationToken) =>
        {
            string baseUrl = $"{httpRequest.Scheme}://{httpRequest.Host}{httpRequest.PathBase}";
            ManifestSingleResponseDto? manifest = await catalog
                .GetManifestAsync(packageIdentifier, version, channel, baseUrl, cancellationToken)
                .ConfigureAwait(false);

            if (manifest is null)
            {
                return Results.NotFound(new WinGetErrorDto[]
                {
                    new()
                    {
                        ErrorCode = 404,
                        ErrorMessage = $"Package manifest '{packageIdentifier}' was not found.",
                    },
                });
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
            HttpContext httpContext,
            ICatalogService catalog,
            CancellationToken cancellationToken) =>
        {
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

        return endpoints;
    }
}
