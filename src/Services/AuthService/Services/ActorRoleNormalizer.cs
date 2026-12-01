using ClubReportHub.Shared.Auth;

namespace AuthService.Services;

/// <summary>
/// Normalizes incoming actor role names (including UI aliases) and validates single Google actor role constraints.
/// </summary>
public static class ActorRoleNormalizer
{
    public const string InvalidActorRoleMessage =
        "Each account must have exactly one Google-enabled actor role: ADMIN, STUDENT_AFFAIRS_ADMIN, CLUB_MANAGER, or CLUB_MEMBER.";

    public static string Normalize(string? roleName)
    {
        if (string.IsNullOrWhiteSpace(roleName))
        {
            return string.Empty;
        }

        var normalized = roleName.Trim().ToUpperInvariant();
        return normalized == "STUDENT_AFFAIR"
            ? AuthRoles.StudentAffairsAdmin
            : normalized;
    }

    public static bool TryValidateSingleActorRole(
        IEnumerable<string>? roles,
        out string[] normalizedRoles,
        out string? errorMessage)
    {
        normalizedRoles = (roles ?? [])
            .Select(Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (normalizedRoles.Length != 1 || !ActorAccountPolicy.IsAllowedGoogleActorRole(normalizedRoles[0]))
        {
            errorMessage = InvalidActorRoleMessage;
            return false;
        }

        errorMessage = null;
        return true;
    }
}
