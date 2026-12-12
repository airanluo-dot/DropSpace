using System.Net;
using System.Net.Http.Headers;

namespace DropSpace.Infrastructure.Downloads;

/// <summary>Caller-owned transport, headers and per-hop trust policy. Never enables auto redirects.</summary>
public sealed class DownloadRequestPolicy(HttpClient client, Func<Uri, bool> trusted, Action<HttpRequestMessage>? headers = null, Action<string, int?>? observer = null)
{
    public DownloadRequestPolicy Observe(Action<string, int?> observation) => new(client, trusted, headers,
        (host, status) => { observer?.Invoke(host, status); observation(host, status); });
    internal void EnsureTrusted(Uri uri)
    {
        if (!trusted(uri) || uri.UserInfo.Length != 0) throw new InvalidDataException("Untrusted download destination.");
    }

    internal static bool HasEncoding(HttpResponseMessage response) =>
        response.Content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase));

    // Some servers send just the requested probe byte with HTTP 200. When
    // framing cannot distinguish that from the whole file, issue a plain GET.
    internal static bool CanReuseFullResponse(HttpResponseMessage response, long? expectedBytes = null) =>
        response.StatusCode == HttpStatusCode.OK && !response.Content.Headers.Contains("Content-Range") &&
        !HasEncoding(response) && response.Content.Headers.ContentLength is > 1 and var length &&
        (expectedBytes is null || expectedBytes == length);

    public async Task<HttpResponseMessage> SendAsync(Uri uri, long? from, long? to, string? etag, CancellationToken token)
    {
        for (var hop = 0; hop < 6; hop++)
        {
            EnsureTrusted(uri);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            headers?.Invoke(request);
            request.Headers.AcceptEncoding.Clear();
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
            if (from is not null) request.Headers.Range = new RangeHeaderValue(from, to);
            if (etag is not null) request.Headers.IfRange = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(etag));
            observer?.Invoke(uri.Host, null);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            try
            {
                observer?.Invoke(uri.Host, (int)response.StatusCode);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    var location = response.Headers.Location;
                    response.Dispose();
                    if (location is null) throw new InvalidDataException("Missing download redirect.");
                    uri = new Uri(uri, location);
                    continue;
                }
                return response;
            }
            catch
            {
                // Until handoff to the caller, this method owns the response body.
                // Observer/redirect failures must not leak its connection or stream.
                response.Dispose();
                throw;
            }
        }
        throw new InvalidDataException("Too many download redirects.");
    }
}
