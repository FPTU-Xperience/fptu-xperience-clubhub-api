namespace ActivityService.Models;

public sealed class AttendanceQrCode
{
    public string CodeHash { get; init; } = string.Empty;
    public int ActivityId { get; init; }
    public int SessionId { get; init; }
    public Guid SessionVersion { get; init; }
    public DateTimeOffset IssuedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public int? ParticipantUserId { get; init; }
    public DateTimeOffset? RedeemedAt { get; set; }
    public int? RedeemedByUserId { get; set; }
}
