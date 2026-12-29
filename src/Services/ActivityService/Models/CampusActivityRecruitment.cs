namespace ActivityService.Models;

public sealed class CampusActivityRecruitment
{
    public int ActivityId { get; set; }
    public Guid Version { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Status { get; set; } = "DRAFT";
    public string PositionsJson { get; set; } = "[]";
}

public sealed class CampusActivityRecruitmentApplication
{
    public Guid Id { get; set; }
    public int ActivityId { get; set; }
    public Guid PositionId { get; set; }
    public int UserId { get; set; }
    public string DisplayName { get; set; } = "";
    public string Status { get; set; } = "PENDING";
    public string? DecisionNote { get; set; }
    public Guid? DutyId { get; set; }
    public Guid Version { get; set; }
    public DateTimeOffset AppliedAtUtc { get; set; }
    public int? DecidedBy { get; set; }
    public DateTimeOffset? DecidedAtUtc { get; set; }
}
