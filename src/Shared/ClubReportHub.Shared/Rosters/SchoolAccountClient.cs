using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;

namespace ClubReportHub.Shared.Rosters;

public sealed class SchoolAccountClient(HttpClient client, IConfiguration configuration)
{
    public bool IsSchoolEmail(string email) => SchoolRosterEmail.IsValid(email);

    public async Task<ManualSchoolAccountResult> PrepareManualAsync(ManualSchoolAccountInput input, CancellationToken ct)
    {
        var secret = configuration["Security:InternalWorkflowToken"];
        if (string.IsNullOrWhiteSpace(secret)) throw new HttpRequestException("School account authority is unconfigured.");
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/internal/semester-roster/accounts/manual")
        { Content = JsonContent.Create(input) };
        request.Headers.Add("X-Internal-Workflow-Token", secret);
        using var response = await client.SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            throw new RosterException(409, "STUDENT_ACCOUNT_CONFLICT", "Tài khoản đã thay đổi hoặc không đủ điều kiện cấp mật khẩu lần đầu.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ManualSchoolAccountResult>(ct)
            ?? throw new HttpRequestException("Invalid account response.");
    }

    public async Task<IReadOnlyList<SchoolAccount>> ProvisionAsync(IEnumerable<string> emails, string campus, CancellationToken ct)
    {
        var result = new List<SchoolAccount>();
        foreach (var batch in emails.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(500))
            result.AddRange(await Send("provision", new SchoolAccountProvisionInput(campus, batch), ct));
        return result;
    }

    public async Task<IReadOnlyList<SchoolAccount>> EmailsAsync(IEnumerable<string> emails, CancellationToken ct)
    {
        var result = new List<SchoolAccount>();
        foreach (var batch in emails.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(500))
            result.AddRange(await Resolve(new SchoolAccountQuery(Emails: batch), ct));
        return result;
    }
    public async Task<IReadOnlyList<SchoolAccount>> UsersAsync(IEnumerable<int> ids, CancellationToken ct)
    {
        var result = new List<SchoolAccount>();
        foreach (var batch in ids.Distinct().Chunk(500)) result.AddRange(await Resolve(new SchoolAccountQuery(UserIds: batch), ct));
        return result;
    }
    private Task<IReadOnlyList<SchoolAccount>> Resolve(SchoolAccountQuery query, CancellationToken ct) =>
        Send("resolve", query, ct);

    private async Task<IReadOnlyList<SchoolAccount>> Send<T>(string operation, T input, CancellationToken ct)
    {
        var secret = configuration["Security:InternalWorkflowToken"];
        if (string.IsNullOrWhiteSpace(secret)) throw new HttpRequestException("School account authority is unconfigured.");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/internal/semester-roster/accounts/{operation}") { Content = JsonContent.Create(input) };
        request.Headers.Add("X-Internal-Workflow-Token", secret);
        using var response = await client.SendAsync(request, ct);
        if (operation == "provision" && response.StatusCode == System.Net.HttpStatusCode.Conflict)
            throw new RosterException(409, "ROSTER_CHANGED", "Account identity or eligibility changed. Reload the roster and try again.");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<SchoolAccount[]>(ct) ?? throw new HttpRequestException("Invalid account response.");
    }
}
