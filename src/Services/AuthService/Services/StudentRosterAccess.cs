using System.Text.Json;
using AuthService.Models;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Rosters;

namespace AuthService.Services;

public enum StudentRosterAccessStatus { Allowed, Denied, Unavailable }

public sealed class StudentRosterAccess(SemesterRosterClient roster, IConfiguration configuration, ILogger<StudentRosterAccess> logger)
{
    public Task<StudentRosterAccessStatus> CheckSessionAsync(User user, CancellationToken ct) =>
        ActorAccountPolicy.IsStudent(user) && string.IsNullOrWhiteSpace(user.GoogleSubject) && string.IsNullOrEmpty(user.PasswordHash)
            ? Task.FromResult(StudentRosterAccessStatus.Denied)
            : CheckAsync(user, ct);

    public async Task<StudentRosterAccessStatus> CheckAsync(User user, CancellationToken ct)
    {
        if (!ActorAccountPolicy.IsStudent(user)) return StudentRosterAccessStatus.Allowed;
        var email = user.Email.Trim().ToLowerInvariant();
        if (!SchoolRosterEmail.IsAllowed(email, configuration) || !CampusCodes.FiveCampuses.Contains(user.CampusCode))
            return StudentRosterAccessStatus.Denied;

        try
        {
            return await roster.CanStudentSignInAsync(new(user.Id, email, user.CampusCode), ct)
                ? StudentRosterAccessStatus.Allowed : StudentRosterAccessStatus.Denied;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Cannot verify student roster eligibility.");
            return StudentRosterAccessStatus.Unavailable;
        }
    }
}
