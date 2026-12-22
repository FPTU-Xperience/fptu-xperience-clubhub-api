using System.Net.Http.Headers;
using System.Text.Json;

namespace NotificationService.Push;

internal sealed class ExpoPushClient(HttpClient http, IConfiguration configuration)
{
    private const string ExpoBase = "https://exp.host/--/api/v2/push/";
    internal sealed record Result(string Status, string? ReceiptId, string? ErrorCode);

    internal async Task<Result> SendAsync(string token, int notificationId, CancellationToken ct)
    {
        using var response = await PostAsync("send", new
        {
            to = token,
            title = "ClubHub",
            body = "Bạn có thông báo mới.",
            channelId = "clubhub-updates",
            ttl = 86400,
            data = new { notificationId },
        }, ct);
        var ticket = response.RootElement.GetProperty("data");
        if (ticket.ValueKind == JsonValueKind.Array) ticket = ticket[0];
        return Parse(ticket);
    }

    internal async Task<Result?> ReceiptAsync(string receiptId, CancellationToken ct)
    {
        using var response = await PostAsync("getReceipts", new { ids = new[] { receiptId } }, ct);
        var receipts = response.RootElement.GetProperty("data");
        return receipts.TryGetProperty(receiptId, out var receipt) ? Parse(receipt) : null;
    }

    private async Task<JsonDocument> PostAsync(string path, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ExpoBase + path) { Content = JsonContent.Create(body) };
        if (configuration["MobilePush:ExpoAccessToken"] is { Length: > 0 } credential)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    private static Result Parse(JsonElement value) => new(
        value.GetProperty("status").GetString() ?? throw new JsonException("Invalid Expo response status."),
        value.TryGetProperty("id", out var id) ? id.GetString() : null,
        value.TryGetProperty("details", out var details) && details.TryGetProperty("error", out var error) ? error.GetString() : null);
}
