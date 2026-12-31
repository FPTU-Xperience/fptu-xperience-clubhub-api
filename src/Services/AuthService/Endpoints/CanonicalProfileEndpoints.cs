using System.Text.Json;
using System.Text.Json.Nodes;
using System.Globalization;
using AuthService.Data;
using AuthService.Models;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;

namespace AuthService.Endpoints;

public static class CanonicalProfileEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public static void MapCanonicalProfileEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/users/me/profile", async (AuthDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == http.User.GetUserId(), ct);
            if (user is null) return Results.NotFound();
            if (!user.IsActive || user.IsLocked) return Results.Forbid();
            var profile = await db.UserProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user.Id, ct);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(Response(user, profile));
        }).RequireAuthorization(AuthPolicies.AllActors).AddEndpointFilter<CanonicalAcademicReadFilter>();
        app.MapPatch("/api/users/me/profile", PatchAsync).RequireAuthorization(AuthPolicies.AllActors)
            .AddEndpointFilter<SelfProfileRequestFilter>().AddEndpointFilter<CanonicalAcademicReadFilter>();
        app.MapGet("/api/users/{id:int}/profile-summary", async (int id, AuthDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var summary = await db.Users.AsNoTracking()
                .Where(user => user.Id == id && user.IsActive && !user.IsLocked)
                .Select(user => new { user.FullName, user.CampusCode })
                .SingleOrDefaultAsync(ct);
            http.Response.Headers.CacheControl = "no-store";
            return summary is null ? Results.NotFound() : Results.Ok(summary);
        }).RequireAuthorization(AuthPolicies.AllActors).WithTags("Users");
        app.MapPost("/api/internal/experience/user-profiles", async (int[] userIds, AuthDbContext db, HttpContext http, IConfiguration configuration, CancellationToken ct) =>
        {
            if (!VerifiedExperienceRules.InternalRequest(http, configuration)) return Results.Forbid();
            if (userIds.Length is 0 or > 500 || userIds.Distinct().Count() != userIds.Length) return Results.BadRequest();
            var users = await db.Users.AsNoTracking().Where(x => userIds.Contains(x.Id)).ToListAsync(ct);
            var profiles = await db.UserProfiles.AsNoTracking().Where(x => userIds.Contains(x.UserId)).ToDictionaryAsync(x => x.UserId, ct);
            return Results.Ok(users.Select(u => new
            {
                u.Id,
                u.FullName,
                u.Email,
                u.CampusCode,
                u.IsActive,
                u.IsLocked,
                profile = profiles.TryGetValue(u.Id, out var p) ? Response(u, p, false) : null
            }));
        }).AllowAnonymous().ExcludeFromDescription();
    }

    private static object Response(User user, CanonicalUserProfile? profile, bool includePrivate = true)
    {
        var text = new Dictionary<string, object?>
        {
            ["displayName"] = profile?.DisplayName ?? user.FullName,
            ["about"] = profile?.About ?? "",
            ["skills"] = JsonSerializer.Deserialize<string[]>(profile?.SkillsJson ?? "[]"),
            ["interests"] = JsonSerializer.Deserialize<string[]>(profile?.InterestsJson ?? "[]")
        };
        var personal = new Dictionary<string, object?> { ["phoneNumber"] = profile?.PhoneNumber };
        var editable = new List<string> { "profile.displayName", "profile.about", "profile.skills", "profile.interests", "personal.phoneNumber" };
        if (includePrivate)
        {
            text["headline"] = profile?.Headline ?? "";
            text["avatarUrl"] = profile?.AvatarUrl; text["coverImageUrl"] = profile?.CoverImageUrl;
            text["artwork"] = ProfileArtworkRules.ReadStored(profile?.ArtworkJson);
            personal["dateOfBirth"] = profile?.DateOfBirth; personal["address"] = profile?.Address;
            editable.AddRange(["profile.headline", "personal.dateOfBirth", "personal.address", "profile.avatarUrl", "profile.coverImageUrl", "profile.artwork"]);
            editable.AddRange(["academic.major", "onboarding.completed", "onboarding.version", "onboarding.syncTimetable"]);
        }
        var response = new Dictionary<string, object?>
        {
            ["userId"] = user.Id,
            ["version"] = profile?.Version ?? Guid.Empty,
            ["profileSource"] = "user-profile",
            ["identityProvenance"] = "PROJECT_ACCOUNT",
            ["profile"] = text,
            ["personal"] = personal,
            ["editableFields"] = editable
        };
        if (includePrivate)
        {
            response["academic"] = new
            {
                major = profile?.DeclaredMajor,
                majorAvailability = string.IsNullOrWhiteSpace(profile?.DeclaredMajor) ? "NO_AUTHORITATIVE_SOURCE" : "SELF_DECLARED"
            };
            response["onboarding"] = new
            {
                version = profile?.OnboardingVersion ?? 0,
                syncTimetable = profile?.SyncTimetable ?? false,
                completedAt = profile?.OnboardingCompletedAtUtc
            };
        }
        return response;
    }

    private static async Task<IResult> PatchAsync(AuthDbContext db, HttpContext http, CancellationToken ct)
    {
        var request = await BoundedJsonRequest.ReadAsync<JsonElement>(http, 32768, ct);
        if (request.ValueKind != JsonValueKind.Object || request.EnumerateObject().Any(x => x.Name is not ("expectedVersion" or "profile" or "personal" or "academic" or "onboarding"))
            || request.EnumerateObject().GroupBy(x => x.Name).Any(x => x.Count() > 1)
            || !request.TryGetProperty("expectedVersion", out var version) || version.ValueKind != JsonValueKind.String || !version.TryGetGuid(out var expected))
            return ApiOperations.Error(400, "INVALID_SELF_PROFILE", "Provide editable profile/personal fields and expectedVersion.");
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == http.User.GetUserId(), ct);
        if (user is null || !user.IsActive || user.IsLocked) return Results.Forbid();
        return await ApiOperations.ExecuteAsync(http, db, request, async () =>
        {
            var row = await db.UserProfiles.SingleOrDefaultAsync(x => x.UserId == user.Id, ct);
            if ((row?.Version ?? Guid.Empty) != expected) return ApiOperations.Error(409, "STALE_PROFILE", "Reload your profile.");
            if (row is null) { row = new CanonicalUserProfile { UserId = user.Id, DisplayName = user.FullName }; db.UserProfiles.Add(row); }
            var changed = false;
            var completeOnboarding = false;
            var artwork = ProfileArtworkRules.ReadStored(row.ArtworkJson);
            var explicitArtwork = false;
            foreach (var section in request.EnumerateObject().Where(x => x.Name != "expectedVersion"))
            {
                if (section.Value.ValueKind != JsonValueKind.Object || section.Value.EnumerateObject().GroupBy(x => x.Name).Any(x => x.Count() > 1)) return Results.BadRequest();
                foreach (var field in section.Value.EnumerateObject())
                {
                    var path = section.Name + "." + field.Name;
                    if (section.Name is "academic" or "onboarding")
                    {
                        if (path == "academic.major")
                        {
                            if (field.Value.ValueKind != JsonValueKind.String || !StudentOnboardingRules.IsMajor(field.Value.GetString()))
                                return ApiOperations.Error(400, "INVALID_MAJOR", "Choose a supported declared major.");
                            row.DeclaredMajor = field.Value.GetString()!.Trim();
                        }
                        else if (path == "onboarding.version")
                        {
                            if (field.Value.ValueKind != JsonValueKind.Number || !field.Value.TryGetInt32(out var schema) || schema != 1)
                                return ApiOperations.Error(400, "INVALID_ONBOARDING_VERSION", "Use onboarding version 1.");
                            row.OnboardingVersion = schema;
                        }
                        else if (path == "onboarding.syncTimetable")
                        {
                            if (field.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Results.BadRequest();
                            row.SyncTimetable = field.Value.GetBoolean();
                        }
                        else if (path == "onboarding.completed")
                        {
                            if (field.Value.ValueKind != JsonValueKind.True) return Results.BadRequest();
                            completeOnboarding = true;
                        }
                        else return ApiOperations.Error(403, "PROFILE_FIELD_FORBIDDEN", "Academic identity and completion timestamps are server-owned.");
                        changed = true;
                        continue;
                    }
                    if (path == "profile.artwork")
                    {
                        try { artwork = ProfileArtworkRules.Normalize(field.Value); }
                        catch (Exception e) when (e is ArgumentException or InvalidOperationException or KeyNotFoundException or JsonException)
                        { return ApiOperations.Error(400, "INVALID_PROFILE_ARTWORK", "Use a supported artwork document."); }
                        explicitArtwork = true;
                    }
                    else if (path is "profile.skills" or "profile.interests")
                    {
                        if (field.Value.ValueKind != JsonValueKind.Array || field.Value.GetArrayLength() > 30
                            || field.Value.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(x.GetString()) || x.GetString()!.Length > 100)) return Results.BadRequest();
                        var json = JsonSerializer.Serialize(field.Value.EnumerateArray().Select(x => x.GetString()!.Trim()).Distinct().ToArray());
                        if (field.Name == "skills") row.SkillsJson = json; else row.InterestsJson = json;
                    }
                    else
                    {
                        if (path is not ("profile.displayName" or "profile.about" or "personal.phoneNumber" or "profile.headline" or "personal.dateOfBirth" or "personal.address" or "profile.avatarUrl" or "profile.coverImageUrl")) return ApiOperations.Error(403, "PROFILE_FIELD_FORBIDDEN", "Identity, roles and account state are read-only.");
                        var nullable = path is "personal.phoneNumber" or "profile.headline" or "personal.dateOfBirth" or "personal.address" or "profile.avatarUrl" or "profile.coverImageUrl";
                        if (field.Value.ValueKind != JsonValueKind.String && !(nullable && field.Value.ValueKind == JsonValueKind.Null)) return Results.BadRequest();
                        var text = field.Value.ValueKind == JsonValueKind.Null ? null : field.Value.GetString()!.Trim();
                        if (path is "profile.avatarUrl" or "profile.coverImageUrl")
                        {
                            var url = await SelfProfileMediaVerifier.Resolve(path, text, db, http, ct);
                            if (path == "profile.avatarUrl") row.AvatarUrl = url; else row.CoverImageUrl = url;
                            changed = true; continue;
                        }
                        if (path == "profile.displayName" && (string.IsNullOrWhiteSpace(text) || text.Length > 120)
                            || path == "profile.about" && text?.Length > 2000
                            || path == "personal.phoneNumber" && text is not null && (text.Length > 20 || text.Any(c => !char.IsAsciiDigit(c) && c is not ('+' or ' ' or '-' or '(' or ')')))) return Results.BadRequest();
                        if (path == "profile.headline" && text is not null && (text.Length > 160 || text.Any(char.IsControl))
                            || path == "personal.address" && text is not null && (text.Length > 300 || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n')))) return Results.BadRequest();
                        var today = DateOnly.FromDateTime((http.RequestServices.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow).ToOffset(TimeSpan.FromHours(7)).Date);
                        if (path == "personal.dateOfBirth" && text is not null && (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var birth) || birth > today)) return Results.BadRequest();
                        if (path == "profile.displayName") row.DisplayName = text!;
                        else if (path == "profile.about") row.About = text!;
                        else if (path == "personal.phoneNumber") row.PhoneNumber = text;
                        else if (path == "profile.headline") row.Headline = string.IsNullOrWhiteSpace(text) ? null : text;
                        else if (path == "personal.dateOfBirth") row.DateOfBirth = text;
                        else row.Address = string.IsNullOrWhiteSpace(text) ? null : text;
                    }
                    changed = true;
                }
            }
            if (!changed) return ApiOperations.Error(400, "EMPTY_PATCH", "Provide an editable field.");
            if (artwork is not null)
            {
                if (explicitArtwork)
                {
                    foreach (var kind in new[] { "avatar", "cover" })
                    {
                        if (artwork[kind] is not JsonObject entry) continue;
                        var imageField = kind == "avatar" ? "profile.avatarUrl" : "profile.coverImageUrl";
                        foreach (var key in new[] { "publishedUrl", "sourceUrl" })
                            if (entry[key] is JsonValue value) entry[key] = await SelfProfileMediaVerifier.Resolve(imageField, value.GetValue<string>(), db, http, ct);
                        if (entry["frameOverlay"] is JsonObject overlay)
                            overlay["url"] = await SelfProfileMediaVerifier.Resolve("profile.avatarUrl", overlay["url"]!.GetValue<string>(), db, http, ct);
                        if (entry["publishedUrl"]!.GetValue<string>() != (kind == "avatar" ? row.AvatarUrl : row.CoverImageUrl))
                            return ApiOperations.Error(400, "ARTWORK_IMAGE_MISMATCH", "Artwork must bind the saved profile image.");
                    }
                }
                else ProfileArtworkRules.PruneUnboundEntries(artwork, row.AvatarUrl, row.CoverImageUrl);
            }
            // Verified URLs can be longer than staging URLs. Bound the stored form too.
            try { row.ArtworkJson = artwork is null ? null : ProfileArtworkRules.Normalize(JsonSerializer.SerializeToElement(artwork))!.ToJsonString(); }
            catch (ArgumentException) { return ApiOperations.Error(400, "INVALID_PROFILE_ARTWORK", "The saved artwork document is too large."); }
            if (completeOnboarding)
            {
                if (row.OnboardingVersion != 1 || !StudentOnboardingRules.IsMajor(row.DeclaredMajor)
                    || JsonSerializer.Deserialize<string[]>(row.InterestsJson)!.Distinct(StringComparer.OrdinalIgnoreCase).Count() < 3)
                    return ApiOperations.Error(400, "INCOMPLETE_ONBOARDING", "Choose a major and at least three distinct interests.");
                row.OnboardingCompletedAtUtc ??= http.RequestServices.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
            }
            row.Version = Guid.NewGuid(); row.UpdatedAtUtc = DateTimeOffset.UtcNow; await db.SaveChangesAsync(ct);
            return Results.Ok(Response(user, row));
        }, ct, required: false);
    }
}
