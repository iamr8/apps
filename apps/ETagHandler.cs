using System.Net;
using System.Net.Http.Headers;

namespace apps;

/// <summary>
/// Sends the stored <c>ETag</c> of an earlier response as <c>If-None-Match</c>
/// (<see href="https://www.rfc-editor.org/rfc/rfc9110.html#section-13.1.2">RFC 9110, section 13.1.2</see>).
/// When the server answers <c>304 Not Modified</c>, the caller gets the stored body as a <c>200</c>.
/// </summary>
/// <remarks>
/// The server is asked every time, so a result is never older than the request. Requests with credentials,
/// with their own <c>If-None-Match</c>, or marked <c>no-store</c> on either side are left alone.
/// </remarks>
public sealed class ETagHandler(string clientName, HttpResponseStore store) : DelegatingHandler
{
    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get
            || request.Headers.Authorization is not null
            || request.Headers.IfNoneMatch.Count > 0
            || request.Headers.CacheControl?.NoStore == true)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        // Clients send different headers, so the same URL can have a different body per client.
        var key = $"{clientName} {request.RequestUri}";
        var stored = await store.ReadAsync(key, cancellationToken).ConfigureAwait(false);
        if (stored is not null)
        {
            // Azure Blob storage (NuGet, .NET releases) sends ETags without the required quotes, so the raw value is used.
            request.Headers.TryAddWithoutValidation("If-None-Match", stored.ETag);
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotModified && stored is not null)
        {
            store.Touch(key);
            response.StatusCode = HttpStatusCode.OK;
            response.Content = new ByteArrayContent(stored.Body);
            if (MediaTypeHeaderValue.TryParse(stored.ContentType, out var contentType))
            {
                response.Content.Headers.ContentType = contentType;
            }
        }
        else if (response.StatusCode == HttpStatusCode.OK
                 && response.Headers.TryGetValues("ETag", out var etags)
                 && etags.FirstOrDefault() is { Length: > 0 } etag
                 && response.Headers.CacheControl?.NoStore != true)
        {
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            await store.WriteAsync(key, new StoredResponse(etag, response.Content.Headers.ContentType?.ToString(), body), cancellationToken).ConfigureAwait(false);
        }

        return response;
    }
}
