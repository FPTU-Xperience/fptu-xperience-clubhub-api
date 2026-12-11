using System.Security.Cryptography;
using System.Text;
using ActivityService.Contracts;
using ActivityService.Data;
using ActivityService.Models;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace ActivityService.Services;

public static class AttendanceChallenge
{
    public const int RotationSeconds = 300;

    public static bool Configured(IConfiguration configuration) =>
        Encoding.UTF8.GetByteCount(configuration["Attendance:SigningKey"] ?? string.Empty) >= 32;

    private static DateTimeOffset SlotStart(DateTimeOffset now) =>
        DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / RotationSeconds * RotationSeconds);

    private static string Issue(ActivitySession session, int participantId, DateTimeOffset slot, IConfiguration configuration)
    {
        var context = FormattableString.Invariant($"attendance-personal-v1|{session.ActivityId}|{session.Id}|{session.Version:N}|{participantId}|{slot.ToUnixTimeSeconds()}");
        return WebEncoders.Base64UrlEncode(HMACSHA256.HashData(Encoding.UTF8.GetBytes(configuration["Attendance:SigningKey"]!), Encoding.UTF8.GetBytes(context)));
    }

    private static string IssueSharedForSlot(ActivitySession session, DateTimeOffset slot, IConfiguration configuration)
    {
        var context = FormattableString.Invariant($"attendance-shared-v1|{session.ActivityId}|{session.Id}|{session.Version:N}|{slot.ToUnixTimeSeconds()}");
        return WebEncoders.Base64UrlEncode(HMACSHA256.HashData(Encoding.UTF8.GetBytes(configuration["Attendance:SigningKey"]!), Encoding.UTF8.GetBytes(context)));
    }

    private static string Hash(string code) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    internal static async Task<(string Code, AttendanceQrCode Record)> IssueAsync(ActivitySession session, int participantId, DateTimeOffset now,
        IConfiguration configuration, ActivityDbContext db, CancellationToken cancellationToken)
    {
        var issuedAt = SlotStart(now);
        var code = Issue(session, participantId, issuedAt, configuration);
        var hash = Hash(code);
        var existing = await FindByHashAsync(hash, session.ActivityId, db, cancellationToken);
        if (existing is not null) return (code, existing);
        var slotEnd = issuedAt.AddSeconds(RotationSeconds);
        var sessionEnd = session.ClosesAt < session.EndTimeUtc ? session.ClosesAt : session.EndTimeUtc;
        var record = new AttendanceQrCode
        {
            CodeHash = hash, ActivityId = session.ActivityId, SessionId = session.Id, SessionVersion = session.Version,
            ParticipantUserId = participantId, IssuedAt = issuedAt, ExpiresAt = slotEnd < sessionEnd ? slotEnd : sessionEnd
        };
        db.AttendanceQrCodes.Add(record);
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException)
        {
            // Two organizers can open the same session in the same slot.
            db.Entry(record).State = EntityState.Detached;
            existing = await FindByHashAsync(hash, session.ActivityId, db, cancellationToken);
            if (existing is null) throw;
            return (code, existing);
        }
        return (code, record);
    }

    private static Task<AttendanceQrCode?> FindByHashAsync(string hash, int activityId, ActivityDbContext db, CancellationToken cancellationToken) =>
        db.AttendanceQrCodes.AsNoTracking().SingleOrDefaultAsync(row => row.CodeHash == hash && row.ActivityId == activityId, cancellationToken);

    internal static Task<AttendanceQrCode?> FindAsync(string? code, int activityId, ActivityDbContext db, CancellationToken cancellationToken) =>
        code is { Length: 43 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? FindByHashAsync(Hash(code), activityId, db, cancellationToken) : Task.FromResult<AttendanceQrCode?>(null);

    internal static bool IsCurrent(AttendanceQrCode? record, ActivitySession session, DateTimeOffset now, IConfiguration configuration) =>
        record?.ParticipantUserId is int participantId && record.ActivityId == session.ActivityId && record.SessionId == session.Id && record.SessionVersion == session.Version
        && record.IssuedAt == SlotStart(now) && now < record.ExpiresAt && record.CodeHash == Hash(Issue(session, participantId, record.IssuedAt, configuration));

    internal static string IssueShared(ActivitySession session, DateTimeOffset now, IConfiguration configuration) =>
        IssueSharedForSlot(session, SlotStart(now), configuration);

    // Separate purpose from organizer redemption: a web-issued self code never attests to GPS.
    internal static string IssueSelf(ActivitySession session, int actor, DateTimeOffset now, IConfiguration configuration)
    {
        var context = FormattableString.Invariant($"attendance-self-v1|{session.ActivityId}|{session.Id}|{session.Version:N}|{actor}|{SlotStart(now).ToUnixTimeSeconds()}");
        return WebEncoders.Base64UrlEncode(HMACSHA256.HashData(Encoding.UTF8.GetBytes(configuration["Attendance:SigningKey"]!), Encoding.UTF8.GetBytes(context)));
    }

    internal static bool IsCurrentSelf(string? code, ActivitySession session, int actor, DateTimeOffset now, IConfiguration configuration) =>
        code is { Length: 43 } && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(code),
            Encoding.UTF8.GetBytes(IssueSelf(session, actor, now, configuration)));

    internal static DateTimeOffset SharedExpiry(ActivitySession session, DateTimeOffset now)
    {
        var slotEnd = SlotStart(now).AddSeconds(RotationSeconds);
        var sessionEnd = session.ClosesAt < session.EndTimeUtc ? session.ClosesAt : session.EndTimeUtc;
        return slotEnd < sessionEnd ? slotEnd : sessionEnd;
    }

    internal static bool IsCurrentShared(string? code, ActivitySession session, DateTimeOffset now, IConfiguration configuration) =>
        code is { Length: 43 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        && now < SharedExpiry(session, now)
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(code),
            Encoding.UTF8.GetBytes(IssueSharedForSlot(session, SlotStart(now), configuration)));

    public static bool InsideGeofence(ActivitySession session, AttendanceLocation? location, IConfiguration configuration)
    {
        if (location is null || !double.IsFinite(location.Latitude) || !double.IsFinite(location.Longitude)
            || location.Latitude is < -90 or > 90 || location.Longitude is < -180 or > 180
            || !double.IsFinite(location.AccuracyMeters) || location.AccuracyMeters <= 0
            || location.AccuracyMeters > configuration.GetValue("Attendance:MaxAccuracyMeters", 50d)
            || !session.Latitude.HasValue || !session.Longitude.HasValue || !session.RadiusMeters.HasValue) return false;
        const double radians = Math.PI / 180;
        var dLat = (location.Latitude - session.Latitude.Value) * radians;
        var dLon = (location.Longitude - session.Longitude.Value) * radians;
        var a = Math.Pow(Math.Sin(dLat / 2), 2) + Math.Cos(session.Latitude.Value * radians)
            * Math.Cos(location.Latitude * radians) * Math.Pow(Math.Sin(dLon / 2), 2);
        var distance = 6371000d * 2 * Math.Atan2(Math.Sqrt(Math.Clamp(a, 0, 1)), Math.Sqrt(Math.Clamp(1 - a, 0, 1)));
        return distance < session.RadiusMeters.Value;
    }
}
