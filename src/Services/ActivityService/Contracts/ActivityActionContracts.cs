using System.Text.Json.Serialization;
using ClubReportHub.Shared.Experience;

namespace ActivityService.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ActivityApplicationInput(int ClubId, string? Period, string? Title, string? Description,
    string? Objective, string? Location, DateTimeOffset? StartTimeUtc, DateTimeOffset? EndTimeUtc,
    string? Scale, bool IndependentActionsConfirmed, IReadOnlyList<ActivityActionInput>? Actions,
    ApplicationRecruitmentInput? Recruitment, int? ExpectedVersion = null, bool IsInternal = true)
{
    public DiscoveryTagSelection? TagSelection { get; init; }
    public decimal? RawBudget { get; init; }
    public Guid? PolicyVersion { get; init; }
    public ContributionAttributes? FundingAttributes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsContest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ContestRequiresAttendance { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContestSubmissionUrl { get; init; }
    public bool FixedActionXp { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WithoutXp { get; init; }
    public bool IncludeStaff { get; init; }
    public IReadOnlyList<string>? Objectives { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ApplicationObjectiveInput>? ObjectiveDetails { get; init; }
    public ApplicationMapPoint? MapPoint { get; init; }
    public IReadOnlyList<ApplicationStaffingInput>? Staffing { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? VenueIds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ApplicationVenueLocation? VenueLocation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActivityType { get; init; }
}

public sealed record ApplicationMapPoint(double Latitude, double Longitude);

public sealed record ApplicationVenueLocation(ApplicationMapPoint? MapPoint);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApplicationObjectiveInput(string Title, string Description);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApplicationStaffingInput(int UserId, string ActionClientId, string AssignmentKind)
{
    public string? DisplayName { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ActivityActionInput(string ClientId, string? Name, decimal BasePoints,
    string ContributionRole, string ScaleSource, string? Scale, int ExpectedPeople,
    int ExpectedOccurrencesPerPerson, int MaxAwardsPerPerson, int MaxAwardCount,
    string VerificationMethod, string CompletionMode, string StackingRule)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasPeopleLimit { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApplicationRecruitmentInput(string Visibility, string Eligibility,
    IReadOnlyList<ApplicationPositionInput>? Positions);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApplicationPositionInput(string ActionClientId, int Capacity);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ActionVersionInput(int ExpectedVersion);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApplicationReviewInput(int ExpectedVersion, string Decision, string? Reason);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ActivityPublicationInput(bool IsPublished, int ExpectedVersion)
{
    public DateTimeOffset? PublishAtUtc { get; init; }
    public DateTimeOffset? RegistrationOpensAt { get; init; }
    public DateTimeOffset? RegistrationClosesAt { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StaffAssignmentInput(int ExpectedVersion, int UserId, int ActionRuleId, string AssignmentKind);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecruitmentInput(int ExpectedVersion, string Title, string? Description,
    string Visibility, string Eligibility, IReadOnlyList<RecruitmentPositionInput>? Positions);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecruitmentPositionInput(int ActionRuleId, int Capacity, string AssignmentKind);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecruitmentStatusInput(int ExpectedVersion, string Status);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ActionCompletionInput(int ExpectedVersion, string OccurrenceKey, string OccurrenceLabel, string Evidence,
    IReadOnlyList<Guid>? ResourceIds = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecruitmentReviewInput(int ExpectedVersion, int ApplicationVersion, string Decision, string? Reason);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ActionVerificationInput(int ExpectedVersion, int CompletionVersion);
