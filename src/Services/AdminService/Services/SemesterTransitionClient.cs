using System.Net;
using System.Net.Http.Json;

namespace AdminService.Services;

internal sealed class SemesterTransitionClient(IHttpClientFactory clients, IConfiguration configuration)
{
    internal sealed record ReportDeadline(DateOnly DueDate, bool IsActive);

    internal async Task<int[]> Recipients(string campus, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, $"api/internal/semester-transition/recipients/{campus}");
        using var response = await clients.CreateClient("RecommendationAuth").SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<int[]>(ct) ?? throw new HttpRequestException("Missing semester recipients.");
    }

    internal async Task<ReportDeadline?> Deadline(string semester, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, $"api/internal/semester-transition/deadlines/{Uri.EscapeDataString(semester)}");
        using var response = await clients.CreateClient("SemesterTransitionReport").SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ReportDeadline>(ct)
            ?? throw new HttpRequestException("Missing semester report deadline.");
    }

    internal async Task EnsureDeadline(string semester, DateOnly dueDate, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, "api/internal/semester-transition/deadlines");
        request.Content = JsonContent.Create(new { period = semester, dueDate, isActive = true });
        using var response = await clients.CreateClient("SemesterTransitionReport").SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var token = configuration["Security:InternalWorkflowToken"];
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Semester transition requires the internal workflow token.");
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Internal-Workflow-Token", token);
        return request;
    }
}
