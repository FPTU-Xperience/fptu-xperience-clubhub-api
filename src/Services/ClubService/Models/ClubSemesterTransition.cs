namespace ClubService.Models;

public sealed class ClubRolloverPreview
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int ClubId { get; set; }
    public int ActorId { get; set; }
    public string FromSemesterId { get; set; } = "";
    public string ToSemesterId { get; set; } = "";
    public string SourceFingerprint { get; set; } = "";
    public string SnapshotJson { get; set; } = "{}";
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
}

public sealed class ClubSemesterTransition
{
    public Guid Id { get; set; }
    public int ClubId { get; set; }
    public Guid TargetSemesterKey { get; set; }
    public string FromSemesterId { get; set; } = "";
    public string ToSemesterId { get; set; } = "";
    public int ActorId { get; set; }
    public DateTimeOffset CommittedAtUtc { get; set; }
    public string Reason { get; set; } = "";
    public string SnapshotJson { get; set; } = "{}";
}

public sealed class ClubEmergencyNomination
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int ClubId { get; set; }
    public Guid PauseTransitionId { get; set; }
    public int UserId { get; set; }
    public string StudentName { get; set; } = "";
    public string SemesterId { get; set; } = "";
    public Guid RosterVersion { get; set; }
    public Guid Version { get; set; } = Guid.NewGuid();
    public string Status { get; set; } = "PENDING";
    public int ProposedBy { get; set; }
    public DateTimeOffset ProposedAtUtc { get; set; }
    public DateTimeOffset? DecidedAtUtc { get; set; }
    public string Reason { get; set; } = "";
}
