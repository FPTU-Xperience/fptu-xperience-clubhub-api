using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Claims;
using ClubReportHub.Shared.Auth;

namespace ReportService.Clients;

public sealed record ClubDirectorySnapshot(int Id, string Name, bool IsActive)
{
    public string? CampusCode { get; init; }
}

public sealed class ClubDirectoryClient(HttpClient httpClient, ILogger<ClubDirectoryClient> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<IReadOnlyList<ClubDirectorySnapshot>> GetAllAsync(
        string bearerToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/clubs");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Club directory lookup failed with {StatusCode}.", response.StatusCode);
                return [];
            }

            return await response.Content.ReadFromJsonAsync<List<ClubDirectorySnapshot>>(JsonOptions, cancellationToken) ?? [];
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(exception, "Club directory lookup failed.");
            return [];
        }
    }

    public static bool RequiresCampusScope(ClaimsPrincipal user) =>
        user.IsInRole(AuthRoles.StudentAffairsAdmin) && !user.IsInRole(AuthRoles.Admin);

    public async Task<string?> GetClubCampusAsync(int clubId, HttpContext context)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/clubs/{clubId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.GetBearerToken());
        try
        {
            using var response = await httpClient.SendAsync(request, context.RequestAborted);
            response.EnsureSuccessStatusCode();
            var club = await response.Content.ReadFromJsonAsync<ClubDirectorySnapshot>(JsonOptions, context.RequestAborted);
            return club?.Id == clubId ? club.CampusCode : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException
            || (exception is OperationCanceledException && !context.RequestAborted.IsCancellationRequested))
        {
            logger.LogWarning(exception, "Could not resolve the campus of club {ClubId}.", clubId);
            return null;
        }
    }

    public async Task<int[]?> GetCampusClubIdsAsync(HttpContext context)
    {
        var campus = CampusCodes.Normalize(context.User.FindFirstValue("campus"), "");
        if (!CampusCodes.FiveCampuses.Contains(campus))
        {
            return [];
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/clubs?campus={Uri.EscapeDataString(campus)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.GetBearerToken());
        try
        {
            using var response = await httpClient.SendAsync(request, context.RequestAborted);
            response.EnsureSuccessStatusCode();
            var clubs = await response.Content.ReadFromJsonAsync<ClubDirectorySnapshot[]>(JsonOptions, context.RequestAborted);
            return clubs?.Where(club => club.CampusCode == campus).Select(club => club.Id).ToArray();
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException
            || (exception is OperationCanceledException && !context.RequestAborted.IsCancellationRequested))
        {
            logger.LogWarning(exception, "Campus club directory lookup failed.");
            return null;
        }
    }
}
