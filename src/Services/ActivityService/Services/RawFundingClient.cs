using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Experience;
using static ActivityService.Endpoints.ActivityActionHelpers;

namespace ActivityService.Services;

internal sealed class RawFundingClient(HttpClient client, IConfiguration configuration)
{
    internal async Task<RawFundingReceipt> Reserve(string sourceKey, string version, HttpContext http, CancellationToken ct)
    {
        var secret = configuration["Security:InternalWorkflowToken"];
        Require(!string.IsNullOrWhiteSpace(secret), 503, "RAW_AUTHORITY_UNAVAILABLE", "Raw funding authority is unconfigured.");
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/internal/experience/raw-funding/reserve")
        { Content = JsonContent.Create(new ReserveRawFundingRequest(sourceKey, version)) };
        request.Headers.Add("X-Internal-Workflow-Token", secret);
        request.Headers.Add("Idempotency-Key", "raw-reserve:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceKey + ":" + version))));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", http.GetBearerToken());
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            string? code = null;
            try
            {
                using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var root = error.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var envelope)
                    && envelope.ValueKind == JsonValueKind.Object) root = envelope;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String)
                    code = value.GetString();
            }
            catch (JsonException) { }
            var message = code switch
            {
                "RAW_FUNDING_NOT_GRANTED" => "The club has no raw-point grant for this semester. Allocate funding before approving the plan.",
                "RAW_BUDGET_EXCEEDED" => "The opening budget exceeds the available raw-point grant. Check the current balance or request a revised budget.",
                "RAW_POLICY_REQUIRED" => "An approved period policy for this semester and environment is required before reserving funding.",
                "RAW_SOURCE_CHANGED" => "The opening plan changed. Reload the submitted revision before approval.",
                "RAW_SOURCE_REVISION_REQUIRED" or "RAW_RESERVATION_CHANGED" => "This funding revision was already refunded, settled or changed. Request a new plan revision.",
                "RAW_RECONCILIATION_REQUIRED" => "The raw-point balance needs ledger reconciliation before approval.",
                _ => null
            };
            throw new WorkflowException((int)response.StatusCode,
                message is null ? "RAW_RESERVATION_DENIED" : code!,
                message ?? "Raw funding could not be verified. Retry or check the funding authority.");
        }
        var receipt = await response.Content.ReadFromJsonAsync<RawFundingReceipt>(ct);
        Require(receipt is { Status: "RESERVED" } && receipt.Id != Guid.Empty && receipt.SourceKey == sourceKey && receipt.SourceVersion == version,
            502, "INVALID_RAW_RECEIPT", "The raw funding authority did not confirm this source revision.");
        return receipt!;
    }
}
