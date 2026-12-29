using AuthService.Data;
using AuthService.Models;
using AuthService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using Microsoft.EntityFrameworkCore;

namespace AuthService.Endpoints;

public static partial class SchoolAccountEndpoints
{
    public static void MapSchoolAccountEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/internal/semester-transition/recipients/{campus}", async (
            string campus, HttpContext http, AuthDbContext db, IConfiguration configuration, CancellationToken ct) =>
        {
            if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Forbid();
            if (!CampusCodes.FiveCampuses.Contains(campus)) return Results.BadRequest();
            var recipients = await db.Users.AsNoTracking()
                .Where(user => user.IsActive && !user.IsLocked && user.UserRoles.Any(role =>
                    role.Role.Name == AuthRoles.Admin ||
                    (role.Role.Name == AuthRoles.StudentAffairsAdmin && user.CampusCode == campus)))
                .Select(user => user.Id).ToArrayAsync(ct);
            return Results.Ok(recipients);
        }).AllowAnonymous().ExcludeFromDescription();

        app.MapPost("/api/internal/semester-roster/accounts/resolve", async (HttpContext http, AuthDbContext db, IConfiguration configuration, CancellationToken ct) =>
        {
            if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Forbid();
            var input = await BoundedJsonRequest.ReadAsync<SchoolAccountQuery>(http, 256 * 1024, ct);
            var byEmail = input.Emails is not null;
            RosterErrors.Check(byEmail != (input.UserIds is not null)
                && (byEmail ? input.Emails!.Length is > 0 and <= 500 && input.Emails.All(x => !string.IsNullOrWhiteSpace(x) && x.Length <= 200)
                    : input.UserIds!.Length is > 0 and <= 500 && input.UserIds.All(x => x > 0)),
                400, "INVALID_ACCOUNT_QUERY", "Resolve one to 500 emails or user IDs.");
            var emails = input.Emails?.Select(x => x.Trim().ToLowerInvariant()).ToArray() ?? [];
            var ids = input.UserIds ?? [];
            var users = await db.Users.AsNoTracking().Include(x => x.UserRoles).ThenInclude(x => x.Role)
                .Where(x => byEmail ? emails.Contains(x.Email.ToLower()) : ids.Contains(x.Id)).ToArrayAsync(ct);
            var userIds = users.Select(x => x.Id).ToArray();
            var profiles = await db.UserProfiles.AsNoTracking().Where(x => userIds.Contains(x.UserId)).ToDictionaryAsync(x => x.UserId, ct);
            return Results.Ok(users.Select(x => new SchoolAccount(x.Id, x.Email.Trim().ToLowerInvariant(),
                profiles.TryGetValue(x.Id, out var profile) && !string.IsNullOrWhiteSpace(profile.DisplayName) ? profile.DisplayName : x.FullName,
                x.CampusCode, x.IsActive, x.IsLocked, IsRosterStudent(x),
                SchoolRosterEmail.IsValid(x.Email.Trim()), CanSetInitialPassword(x))));
        }).AllowAnonymous().ExcludeFromDescription().AddEndpointFilter<RosterExceptionFilter>();
        app.MapPost("/api/internal/semester-roster/accounts/provision", Provision)
            .AllowAnonymous().ExcludeFromDescription().AddEndpointFilter<RosterExceptionFilter>();
        app.MapPost("/api/internal/semester-roster/accounts/manual", PrepareManual)
            .AllowAnonymous().ExcludeFromDescription().AddEndpointFilter<RosterExceptionFilter>();
    }

    private static async Task<IResult> Provision(HttpContext http, AuthDbContext db, IConfiguration configuration, CancellationToken ct)
    {
        if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Forbid();
        var input = await BoundedJsonRequest.ReadAsync<SchoolAccountProvisionInput>(http, 256 * 1024, ct);
        RosterErrors.Check(CampusCodes.FiveCampuses.Contains(input.CampusCode) && input.Emails is { Length: > 0 and <= 500 }
            && input.Emails.All(x => !string.IsNullOrWhiteSpace(x) && x.Length <= 200 && SchoolRosterEmail.IsValid(x.Trim())),
            400, "INVALID_ACCOUNT_QUERY", "Use one to 500 valid email addresses for a canonical campus.");

        var emails = input.Emails.Select(x => x.Trim().ToLowerInvariant()).Distinct().ToArray();
        var users = await db.Users.Include(x => x.UserRoles).ThenInclude(x => x.Role)
            .Where(x => emails.Contains(x.Email.ToLower())).ToArrayAsync(ct);
        RosterErrors.Check(users.All(user => user.CampusCode == input.CampusCode && IsRosterStudent(user)),
            409, "ACCOUNT_SCOPE_CHANGED", "An existing account no longer matches the student campus or role.");
        var existingEmails = users.Select(user => user.Email.ToLowerInvariant()).ToHashSet();
        var missing = emails.Where(email => !existingEmails.Contains(email)).ToArray();
        if (missing.Length == 0) return Results.Ok(users.Select(Account));

        var role = await db.Roles.SingleOrDefaultAsync(x => x.Name == AuthRoles.ClubMember, ct)
            ?? throw new RosterException(503, "ACCOUNT_ROLE_UNAVAILABLE", "The student role is unavailable.");
        var created = missing.Select(email => new User
        {
            Email = email,
            Username = "roster-" + Guid.NewGuid().ToString("N"),
            FullName = email[..email.LastIndexOf('@')],
            CampusCode = input.CampusCode,
            UserRoles = [new UserRole { Role = role }]
        }).ToArray();
        db.Users.AddRange(created);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
        {
            throw new RosterException(409, "ACCOUNT_SCOPE_CHANGED", "Accounts changed during import. Try the roster import again.");
        }

        return Results.Ok(users.Concat(created).Select(Account));
    }

    private static bool IsRosterStudent(User user) =>
        ActorAccountPolicy.HasValidActorConfiguration(user) && ActorAccountPolicy.IsStudent(user);

    private static SchoolAccount Account(User user) =>
        new(user.Id, user.Email.ToLowerInvariant(), user.FullName, user.CampusCode, user.IsActive, user.IsLocked, true, true);
}
