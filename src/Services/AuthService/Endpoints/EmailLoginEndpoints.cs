using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using AuthService.Data;
using AuthService.Models;
using AuthService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Rosters;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AuthService.Endpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EmailLoginRequest(string Email, string Password);
public sealed record SetPasswordRequest(string Password);

public static class EmailLoginEndpoints
{
    private static readonly PasswordHasher<User> Hasher = new();
    private static readonly User DummyUser = new();
    private static readonly string DummyHash = Hasher.HashPassword(DummyUser, Guid.NewGuid().ToString());

    public static void MapEmailLoginEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/auth/email-login", Login).AllowAnonymous().RequireRateLimiting("emailSignInLimit");
        app.MapPut("/api/users/{id:int}/password", async (int id, SetPasswordRequest input,
            AuthDbContext db, RefreshTokenService tokens, IMemoryCache cache, CancellationToken ct) =>
        {
            if (!ValidNewPassword(input.Password)) return Results.BadRequest(new { message = "Mật khẩu phải có từ 12 đến 128 ký tự." });
            var user = await db.Users.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (user is null) return Results.NotFound();
            await SetPassword(user, input.Password, db, tokens, cache);
            return Results.NoContent();
        }).RequireAuthorization(AuthPolicies.SystemAdministration).RequireRateLimiting("emailSignInLimit");
    }

    public static async Task<IResult> Login(EmailLoginRequest input, AuthDbContext db, RefreshTokenService tokens, StudentRosterAccess roster, IConfiguration configuration, HttpContext context, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (string.IsNullOrWhiteSpace(input.Email) || input.Email.Length > 200
            || !new EmailAddressAttribute().IsValid(input.Email.Trim()) || string.IsNullOrEmpty(input.Password) || input.Password.Length > 128)
            return Rejected();
        var email = input.Email.Trim().ToLowerInvariant();
        var user = await db.Users.Include(x => x.UserRoles).ThenInclude(x => x.Role)
            .SingleOrDefaultAsync(x => x.Email.ToLower() == email, ct);
        // Legacy hashes have no provenance. Continue trusting those under the existing school-domain policy.
        var passwordAccepted = user is not null && (!ActorAccountPolicy.IsStudent(user) ||
            (user.PasswordSetByOperator ?? SchoolRosterEmail.IsManagedSchoolEmail(email, configuration)));
        PasswordVerificationResult verified;
        try { verified = Hasher.VerifyHashedPassword(user ?? DummyUser, (passwordAccepted ? user?.PasswordHash : null) ?? DummyHash, input.Password); }
        catch (FormatException) { return Rejected(); }
        if (user is null || !passwordAccepted || string.IsNullOrEmpty(user.PasswordHash) || verified == PasswordVerificationResult.Failed
            || !user.IsActive || user.IsLocked || !ActorAccountPolicy.HasValidActorConfiguration(user)) return Rejected();
        var access = await roster.CheckAsync(user, ct);
        if (access == StudentRosterAccessStatus.Unavailable)
            return Results.Json(new { code = "ROSTER_UNAVAILABLE", message = "Chưa thể kiểm tra danh sách sinh viên. Vui lòng thử lại sau." }, statusCode: 503);
        if (access == StudentRosterAccessStatus.Denied)
            return Results.Json(new { code = "STUDENT_NOT_ON_ROSTER", message = "Bạn chưa có trạng thái đang học trong danh sách sinh viên của học kỳ hiện hành. Vui lòng liên hệ CTSV." }, statusCode: 403);
        if (verified == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = Hasher.HashPassword(user, input.Password);
            await db.SaveChangesAsync(ct);
        }
        var refresh = await tokens.CreateRefreshTokenAsync(user.Id);
        var response = tokens.CreateAuthResponse(user, refresh);
        await BrowserSessionEndpoints.WriteLoginCookie(context, response, tokens);
        return Results.Ok(response);
    }

    private static IResult Rejected() => Results.Json(new { code = "invalid_credentials", message = "Email hoặc mật khẩu không đúng, hoặc tài khoản không được phép đăng nhập." }, statusCode: 401);
    public static bool ValidNewPassword(string? password) => password is { Length: >= 12 and <= 128 } && !string.IsNullOrWhiteSpace(password);

    public static async Task SetPassword(User user, string password, AuthDbContext db, RefreshTokenService tokens, IMemoryCache cache)
    {
        if (!ValidNewPassword(password)) throw new ArgumentException("Password must contain 12–128 characters.", nameof(password));
        user.PasswordHash = Hasher.HashPassword(user, password);
        user.PasswordSetByOperator = true;
        user.SecurityVersion++;
        // This SaveChanges persists the hash, security version and token revocations together.
        await tokens.RevokeForUserAsync(user.Id);
        cache.Remove($"sec_stamp:user:{user.Id}");
    }
}
