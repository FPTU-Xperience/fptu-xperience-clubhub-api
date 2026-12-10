using System.Text.Json.Serialization;
using ActivityService.Services;
using ClubReportHub.Shared.Experience;

namespace ActivityService.Contracts;

public sealed record AttendanceGeofence(double Latitude, double Longitude, double RadiusMeters);
public sealed record AttendancePolicyRequest(string Mode, DateTimeOffset OpensAt, DateTimeOffset ClosesAt,
    AttendanceGeofence? Geofence, bool ManualConfirmationEnabled, int QrRotationSeconds = AttendanceChallenge.RotationSeconds);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateActivitySessionsRequest(Guid ExpectedVersion, AttendancePolicyRequest AttendancePolicy,
    DateTimeOffset? StartAt = null, DateTimeOffset? EndAt = null, string Timezone = "Asia/Ho_Chi_Minh",
    IReadOnlyList<int>? Weekdays = null, TimeOnly? StartTime = null, TimeOnly? EndTime = null,
    DateOnly? RangeStartDate = null, DateOnly? RangeEndDate = null, IReadOnlyList<DateOnly>? ExcludedDates = null,
    string? Location = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateActivitySessionRequest(Guid ExpectedVersion, DateTimeOffset? StartAt = null,
    DateTimeOffset? EndAt = null, string? Location = null, AttendancePolicyRequest? AttendancePolicy = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SessionDecisionRequest(Guid ExpectedVersion, string Reason);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AttendanceLocation(double Latitude, double Longitude, double AccuracyMeters);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SessionCheckInRequest(int SessionId, string Challenge, AttendanceLocation? Location = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResolveAttendanceCodeRequest(string Code);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PersonalAttendanceCodeRequest(AttendanceLocation? Location = null);

/// <summary>
/// Mã QR dùng chung do ban tổ chức hiển thị cho cả phiên. Mã chỉ có hiệu lực
/// trong slot hiện tại và được máy chủ ký; không mang thông tin người tham gia.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SharedAttendanceCodeRequest(string Code, AttendanceLocation? Location = null);

public sealed record ActivitySessionResponse(int Id, int ActivityId, Guid SeriesId, string SemesterId,
    DateTimeOffset StartTime, DateTimeOffset EndTime, string Timezone, string Location, string Mode,
    string Status, Guid Version, object AttendancePolicy, ExperienceSourceSnapshot ScoringSnapshot,
    ActivitySessionCapabilities? Capabilities = null);

public sealed record ActivitySessionCapabilities(bool CanEdit, bool CanClose, bool CanCancel, bool CanRedeemAttendanceCode);
