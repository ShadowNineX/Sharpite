using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Sharpite;

internal delegate ValueTask ConfigureUpdateRequest(HttpRequestMessage request, CancellationToken token);

internal sealed class UpdateHttp(HttpClient client)
{
    internal async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken token,
        ConfigureUpdateRequest? configure = null, HttpStatusCode? allow = null, HttpStatusCode? additionalAllow = null)
    {
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (configure is not null)
            {
                request.Headers.UserAgent.ParseAdd("Sharpite-Updater");
                // Provider headers and credentials belong to the initial request only.
                if (redirects == 0) await configure(request, token).ConfigureAwait(false);
            }
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK || redirects == 0 &&
                (response.StatusCode == allow || response.StatusCode == additionalAllow)) return response;
            using (response)
            {
                if (redirects == 5 || response.StatusCode is not
                        (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or
                         HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) ||
                    response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var next) ||
                    !UpdateManifest.IsHttps(next))
                    throw new HttpRequestException($"Update server returned HTTP {(int)response.StatusCode} without a usable HTTPS response.",
                        null, response.StatusCode);
                uri = next;
            }
        }
    }

    internal static async Task<ReadOnlyMemory<byte>> ReadLimitedAsync(HttpResponseMessage response, int maximum,
        string description, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > maximum)
            throw new InvalidDataException($"The {description} is too large.");
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int count;
        while ((count = await body.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, maximum + 1 - (int)buffer.Length)),
            token).ConfigureAwait(false)) != 0)
        {
            if (count > maximum - buffer.Length) throw new InvalidDataException($"The {description} is too large.");
            buffer.Write(chunk, 0, count);
        }
        return buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
    }

    internal static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, int maximum,
        string description, CancellationToken token)
    {
        var data = await ReadLimitedAsync(response, maximum, description, token).ConfigureAwait(false);
        try { return JsonSerializer.Deserialize(data.Span, type) ?? throw new InvalidDataException($"The {description} is empty."); }
        catch (JsonException ex) { throw new InvalidDataException($"The {description} is invalid.", ex); }
    }
}
