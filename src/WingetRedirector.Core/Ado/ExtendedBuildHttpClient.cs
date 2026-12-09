using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.Common.Diagnostics;
using Microsoft.VisualStudio.Services.WebApi;

namespace WingetRedirector.Core.Ado;

internal sealed class ExtendedBuildHttpClient : BuildHttpClient
{
    private static readonly Guid BuildArtifactsLocationId = new("1db06c96-014e-44e1-ac91-90b2d4b3e984");
    private static readonly HttpClient RedirectHttpClient = new();

    public ExtendedBuildHttpClient(Uri baseUrl, VssCredentials credentials) : base(baseUrl, credentials) { }
    public ExtendedBuildHttpClient(Uri baseUrl, VssCredentials credentials, VssHttpRequestSettings settings) : base(baseUrl, credentials, settings) { }
    public ExtendedBuildHttpClient(Uri baseUrl, VssCredentials credentials, params DelegatingHandler[] handlers) : base(baseUrl, credentials, handlers) { }
    public ExtendedBuildHttpClient(Uri baseUrl, HttpMessageHandler pipeline, bool disposeHandler) : base(baseUrl, pipeline, disposeHandler) { }
    public ExtendedBuildHttpClient(Uri baseUrl, VssCredentials credentials, VssHttpRequestSettings settings, params DelegatingHandler[] handlers) : base(baseUrl, credentials, settings, handlers) { }

    public async Task<List<BuildArtifactFile>> GetFilesAsync(
        string project,
        int buildId,
        string artifactName,
        string fileId,
        CancellationToken cancellationToken = default)
    {
        object routeValues = new { project, buildId };
        List<KeyValuePair<string, string>> queryParameters =
        [
            new("artifactName", artifactName),
            new("fileId", fileId),
            new("fileName", string.Empty),
        ];

        using (VssTraceActivity.GetOrCreate().EnterCorrelationScope())
        using (HttpRequestMessage request = await CreateRequestMessageAsync(
            HttpMethod.Get,
            null,
            BuildArtifactsLocationId,
            routeValues,
            new ApiResourceVersion(7.1),
            null,
            queryParameters,
            null,
            cancellationToken).ConfigureAwait(false))
        using (HttpResponseMessage response = await SendAsync(request, null, cancellationToken).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            BuildArtifactFiles result = await ReadContentAsAsync<BuildArtifactFiles>(response, cancellationToken).ConfigureAwait(false);
            return result.Items ?? [];
        }
    }

    public async Task<(Stream Stream, long? ContentLength)> GetFileStreamAsync(
        string project,
        int buildId,
        string artifactName,
        string fileId,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        object routeValues = new { project, buildId };
        List<KeyValuePair<string, string>> queryParameters =
        [
            new("artifactName", artifactName),
            new("fileId", fileId),
            new("fileName", fileName),
        ];

        HttpResponseMessage response;
        using (HttpRequestMessage request = await CreateRequestMessageAsync(
            HttpMethod.Get,
            BuildArtifactsLocationId,
            routeValues,
            new ApiResourceVersion("7.1"),
            null,
            queryParameters,
            null,
            cancellationToken,
            "application/octet-stream").ConfigureAwait(false))
        {
            response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, null, cancellationToken).ConfigureAwait(false);
        }

        // Cross-host SAS redirects from Azure Artifacts blob storage must not keep the ADO bearer header.
        if (IsRedirect(response.StatusCode) && response.Headers.Location is Uri redirectUri)
        {
            response.Dispose();
            using var redirectedRequest = new HttpRequestMessage(HttpMethod.Get, redirectUri);
            response = await RedirectHttpClient.SendAsync(redirectedRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            response.EnsureSuccessStatusCode();
            long? length = response.Content.Headers.ContentLength;
            Stream rawStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

            if (response.Content.Headers.ContentEncoding.Contains("gzip", StringComparer.OrdinalIgnoreCase))
            {
                Stream decompressed = new GZipStream(rawStream, CompressionMode.Decompress);
                return (new ResponseOwnedStream(decompressed, response), null);
            }

            if (length.HasValue)
            {
                return (new LengthAwareStream(rawStream, length.Value, response), length);
            }

            return (new ResponseOwnedStream(rawStream, response), null);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static bool IsRedirect(HttpStatusCode code)
        => code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private sealed class ResponseOwnedStream(Stream innerStream, HttpResponseMessage response) : DelegatingStream(innerStream)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                response.Dispose();
            }
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync().ConfigureAwait(false);
            response.Dispose();
        }
    }

    private sealed class LengthAwareStream(Stream innerStream, long length, HttpResponseMessage response) : DelegatingStream(innerStream)
    {
        public override long Length { get; } = length;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                response.Dispose();
            }
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync().ConfigureAwait(false);
            response.Dispose();
        }
    }
}
