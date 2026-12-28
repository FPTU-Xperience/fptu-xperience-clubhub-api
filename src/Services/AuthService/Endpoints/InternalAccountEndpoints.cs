using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using AuthService.Data;
using AuthService.Models;
using AuthService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Rosters;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AuthService.Endpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InternalRegisterRequest(string Username, string Email, string Password, string DisplayName);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InternalLoginRequest(string Email, string Password);

public static class InternalAccountEndpoints
{
    public static void MapInternalAccountEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/auth/internal/register", async (InternalRegisterRequest input, AuthDbContext db, IConfiguration configuration, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Username) || input.Username.Length is < 3 or > 100
                || input.Username.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))
                || string.IsNullOrWhiteSpace(input.Email) || input.Email.Length > 200 || !new EmailAddressAttribute().IsValid(input.Email)
                || string.IsNullOrWhiteSpace(input.DisplayName) || input.DisplayName.Trim().Length > 120
                || input.Password is null || input.Password.Length is < 12 or > 128)
                return ApiOperations.Error(400, "INVALID_ACCOUNT", "Check username, email, displayName and a 12–128 character password.");
            var email = input.Email.Trim().ToLowerInvariant(); var username = input.Username.Trim().ToLowerInvariant();
            // Roster imports reuse accounts by email. Never let a caller claim a school address without verification.
            if (SchoolRosterEmail.IsManagedSchoolEmail(email, configuration))
                return ApiOperations.Error(403, "SCHOOL_ACCOUNT_MANAGED", "Tài khoản email trường do nhà trường cấp.");
            if (await db.Users.AnyAsync(x => x.Email == email || x.Username == username, ct)) return ApiOperations.Error(409, "ACCOUNT_EXISTS", "An account already exists.");
            var role = await db.Roles.SingleOrDefaultAsync(x => x.Name == AuthRoles.ClubMember, ct);
            if (role is null) return ApiOperations.Error(503, "ACCOUNT_ROLE_UNAVAILABLE", "The student actor role is unavailable.");
            var user = new User { Username = username, Email = email, FullName = input.DisplayName.Trim(), PasswordSetByOperator = false };
            user.PasswordHash = new PasswordHasher<User>().HashPassword(user, input.Password);
            user.UserRoles.Add(new UserRole { Role = role }); db.Users.Add(user);
            try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) { return ApiOperations.Error(409, "ACCOUNT_EXISTS", "An account already exists."); }
            return Results.Created("/api/users/me", new { userId = user.Id, identityProvenance = "PROJECT_ACCOUNT" });
        }).AllowAnonymous().RequireRateLimiting("googleSignInLimit");
        // Compatibility alias uses the same password verification and session creation.
        app.MapPost("/api/auth/internal/login", EmailLoginEndpoints.Login)
            .AllowAnonymous().RequireRateLimiting("emailSignInLimit");
    }
}
