using System.Text.Json;

namespace AdminService.Services;

/// <summary>
/// Queries upstream services for live system health metrics with short timeouts and graceful fallback.
/// </summary>
internal static class HealthStatsClient
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(2);

    public static async Task<int?> TryFetchMetricAsync(
        IHttpClientFactory httpClientFactory,
        string clientName,
        string relativeUri,
        string? authorizationHeader,
        Func<JsonDocument, int?> extractor,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = httpClientFactory.CreateClient(clientName);
            if (client.BaseAddress is null)
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(RequestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, relativeUri);
            if (!string.IsNullOrWhiteSpace(authorizationHeader))
            {
                request.Headers.TryAddWithoutValidation("Authorization", authorizationHeader);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token);
            return extractor(document);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
