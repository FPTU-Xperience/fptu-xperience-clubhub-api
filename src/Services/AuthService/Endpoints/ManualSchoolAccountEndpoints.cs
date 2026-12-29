using AuthService.Data;
using AuthService.Models;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using static ClubReportHub.Shared.Rosters.RosterErrors;

namespace AuthService.Endpoints;

public static partial class SchoolAccountEndpoints
{
    private static bool CanSetInitialPassword(User user) =>
        user.IsActive && !user.IsLocked && IsRosterStudent(user)
        && string.IsNullOrEmpty(user.PasswordHash) && string.IsNullOrEmpty(user.GoogleSubject);

    private static async Task<IResult> PrepareManual(HttpContext http, AuthDbContext db,
        IConfiguration configuration, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Forbid();
        var input = await BoundedJsonRequest.ReadAsync<ManualSchoolAccountInput>(http, 4096, ct);
        var email = input.Email?.Trim().ToLowerInvariant() ?? "";
        var fullName = input.FullName?.Trim();
        Check(CampusCodes.FiveCampuses.Contains(input.CampusCode) && email.Length <= 200
            && SchoolRosterEmail.IsValid(email) && StudentInitialPassword.IsValid(input.InitialPassword)
            && (input.UserId is > 0 ? input.EnrollmentId == Guid.Empty && fullName is null
                : input.UserId is null && input.EnrollmentId != Guid.Empty && fullName is { Length: > 0 and <= 200 }),
            400, "INVALID_MANUAL_ACCOUNT", "Use a school email, a valid student identity and a generated initial password.");

        var username = $"roster-{input.EnrollmentId:N}";
        var hasher = new PasswordHasher<User>();
        var user = await db.Users.Include(x => x.UserRoles).ThenInclude(x => x.Role)
            .SingleOrDefaultAsync(x => x.Email.ToLower() == email, ct);
        var initialPasswordSet = false;
        if (user is null)
        {
            Check(input.UserId is null, 409, "ACCOUNT_SCOPE_CHANGED", "The student account could not be found.");
            var role = await db.Roles.SingleOrDefaultAsync(x => x.Name == AuthRoles.ClubMember, ct)
                ?? throw new RosterException(503, "ACCOUNT_ROLE_UNAVAILABLE", "The student role is unavailable.");
            user = new User
            {
                Email = email, Username = username, FullName = fullName!, CampusCode = input.CampusCode,
                UserRoles = [new UserRole { Role = role }]
            };
            user.PasswordHash = hasher.HashPassword(user, input.InitialPassword);
            db.Users.Add(user);
            initialPasswordSet = true;
        }
        else
        {
            Check(user.CampusCode == input.CampusCode && user.IsActive && !user.IsLocked && IsRosterStudent(user),
                409, "ACCOUNT_SCOPE_CHANGED", "The account is outside the active student scope.");
            if (input.UserId.HasValue)
            {
                Check(input.UserId == user.Id && CanSetInitialPassword(user), 409, "INITIAL_PASSWORD_UNAVAILABLE",
                    "The account already has a sign-in method or is no longer eligible.");
                var hash = hasher.HashPassword(user, input.InitialPassword);
                var updated = await db.Users.Where(x => x.Id == user.Id && x.Email.ToLower() == email
                        && x.CampusCode == input.CampusCode && x.IsActive && !x.IsLocked
                        && (x.GoogleSubject == null || x.GoogleSubject == "")
                        && (x.PasswordHash == null || x.PasswordHash == "")
                        && x.UserRoles.Count() == 1 && x.UserRoles.Any(role => role.Role.Name == AuthRoles.ClubMember
                            || role.Role.Name == AuthRoles.ClubManager))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PasswordHash, hash)
                        .SetProperty(x => x.SecurityVersion, x => x.SecurityVersion + 1), ct);
                Check(updated == 1, 409, "INITIAL_PASSWORD_UNAVAILABLE", "The account state has changed.");
                initialPasswordSet = true;
            }
            else if (user.Username == username)
            {
                // The first attempt may have created Auth data before Admin could commit its roster.
                Check(user.PasswordHash is not null
                    && hasher.VerifyHashedPassword(user, user.PasswordHash, input.InitialPassword) != PasswordVerificationResult.Failed,
                    409, "ACCOUNT_SCOPE_CHANGED", "The enrollment attempt does not match the account.");
                initialPasswordSet = true;
            }
        }

        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
        {
            throw new RosterException(409, "ACCOUNT_SCOPE_CHANGED", "The account was created by another request. Reload and try again.");
        }
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new ManualSchoolAccountResult(Account(user), initialPasswordSet));
    }
}
