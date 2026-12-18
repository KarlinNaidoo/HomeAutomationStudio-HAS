using System.Net;
using System.Text.Json;

namespace HomeAutomation.Gateway.Services;

/// <summary>Thin client for the analytics service, so the UI only ever talks to the hub.</summary>
public sealed class AnalyticsClient(HttpClient http)
{
    public bool Configured => http.BaseAddress is not null;

    public async Task<(HttpStatusCode Status, JsonElement? Body)> GetAsync(string pathAndQuery, CancellationToken ct)
    {
        if (!Configured) return (HttpStatusCode.ServiceUnavailable, null);
        try
        {
            using var res = await http.GetAsync(pathAndQuery, ct);
            if (!res.IsSuccessStatusCode) return (res.StatusCode, null);
            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return (HttpStatusCode.OK, doc.RootElement.Clone());
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return (HttpStatusCode.ServiceUnavailable, null);
        }
    }
}
