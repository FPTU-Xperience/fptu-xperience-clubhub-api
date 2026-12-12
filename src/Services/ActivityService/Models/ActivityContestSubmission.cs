namespace ActivityService.Models;

public sealed class ActivityContestSubmission
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int ActivityId { get; set; }
    public int UserId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public DateTimeOffset SubmittedAtUtc { get; set; }
    public DateTimeOffset? GradedAtUtc { get; set; }
}

public sealed class ActivityContestSubmissionFile
{
    public Guid SubmissionId { get; set; }
    public byte[] Bytes { get; set; } = [];
}
