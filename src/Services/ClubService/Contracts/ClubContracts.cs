using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using ClubReportHub.Shared.Experience;

namespace ClubService.Contracts;

public sealed record ClubDirectoryResponse(
    int Id,
    string Code,
    string Name,
    string Category,
    string Description,
    string? LogoUrl,
    string ContactEmail,
    string ContactPhone,
    string? ScheduleLabel,
    bool IsRecruiting,
    int MemberCount,
    bool IsActive,
    IReadOnlyCollection<ManagerAssignmentResponse> Managers,
    string CampusCode = ClubReportHub.Shared.Auth.CampusCodes.Hanoi)
{
    public IReadOnlyList<DiscoveryTag> DiscoveryTags { get; init; } = [];
    public string? CoverImageUrl { get; init; }
    public string Tagline { get; init; } = string.Empty;
}

public sealed record PublicLeaderResponse(
    string DisplayName,
    string RoleLabel,
    int UserId);

public sealed record ClubPublicDetailResponse(
    int Id,
    string Code,
    string Name,
    string Category,
    string Description,
    string? LogoUrl,
    string? ScheduleLabel,
    bool IsRecruiting,
    string? CoverImageUrl,
    string? LocationLabel,
    int MemberCount,
    string ContactEmail,
    string ContactPhone,
    IReadOnlyCollection<PublicLeaderResponse> PublicLeaders,
    bool IsActive,
    string CampusCode = ClubReportHub.Shared.Auth.CampusCodes.Hanoi)
{
    public Guid Version { get; init; }
    public IReadOnlyList<DiscoveryTag> DiscoveryTags { get; init; } = [];
    public DiscoveryTagSelection? TagSelection { get; init; }
    public System.Text.Json.JsonElement? Schedule { get; init; }
    public string ExpectedLocation { get; init; } = string.Empty;
    public string MajorEvents { get; init; } = string.Empty;
    public string EquipmentNeeds { get; init; } = string.Empty;
    public bool AdvisorNeeded { get; init; }
    public string Tagline { get; init; } = string.Empty;
    public string MembershipRequirements { get; init; } = string.Empty;
    public string Rules { get; init; } = string.Empty;
    public string WebsiteUrl { get; init; } = string.Empty;
    public string SocialUrl { get; init; } = string.Empty;
}

public sealed record ClubResponse(
    int Id,
    string Code,
    string Name,
    string Category,
    string Description,
    string? LogoUrl,
    string ContactEmail,
    string ContactPhone,
    bool IsActive,
    string? ScheduleLabel,
    bool IsRecruiting,
    IReadOnlyCollection<ManagerAssignmentResponse> Managers,
    IReadOnlyCollection<ClubMembershipResponse> Members,
    string CampusCode = ClubReportHub.Shared.Auth.CampusCodes.Hanoi)
{
    public string LifecycleStatus { get; init; } = "ACTIVE";
    public DateTimeOffset? PausedAtUtc { get; init; }
    public string? PausedReason { get; init; }
    public Guid Version { get; init; }
    public IReadOnlyList<DiscoveryTag> DiscoveryTags { get; init; } = [];
    public DiscoveryTagSelection? TagSelection { get; init; }
    public string? CoverImageUrl { get; init; }
    public System.Text.Json.JsonElement? Schedule { get; init; }
    public string ExpectedLocation { get; init; } = string.Empty;
    public string MajorEvents { get; init; } = string.Empty;
    public string EquipmentNeeds { get; init; } = string.Empty;
    public bool AdvisorNeeded { get; init; }
    public string Tagline { get; init; } = string.Empty;
    public string MembershipRequirements { get; init; } = string.Empty;
    public string Rules { get; init; } = string.Empty;
    public string WebsiteUrl { get; init; } = string.Empty;
    public string SocialUrl { get; init; } = string.Empty;
}

public sealed record ManagerAssignmentResponse(
    int Id,
    int ManagerUserId,
    string ManagerName,
    DateTimeOffset AssignedAtUtc,
    DateTimeOffset? EndedAtUtc,
    bool IsActive);

public sealed record ClubMembershipResponse(
    int Id,
    int ClubId,
    string ClubName,
    string ClubCategory,
    int UserId,
    string FullName,
    DateOnly? DateOfBirth,
    string Gender,
    string Email,
    string PhoneNumber,
    string Address,
    string Role,
    string Status,
    string? RequestMessage,
    string PersonalInfo,
    string Goals,
    string Reason,
    string Hobbies,
    string Skills,
    string Expectations,
    string Contributions,
    IReadOnlyDictionary<string, string> AdditionalInfo,
    bool AcceptedClubRules,
    bool CommittedToParticipate,
    string? ReviewNote,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset? ReviewedAtUtc,
    int? ReviewedByUserId)
{
    public Guid Version { get; init; }
    public string ClubCode { get; init; } = string.Empty;
    public string? LogoUrl { get; init; }
    public string Source { get; init; } = "UNKNOWN";
    public string? SemesterId { get; init; }
    public DateTimeOffset? InvitedAt { get; init; }
    public DateTimeOffset? ConsentedAt { get; init; }
    public bool CanAcceptInvitation { get; init; }
    public bool CanWithdraw { get; init; }
}

public sealed record ClubAccessResponse(
    int ClubId,
    string ClubName,
    bool IsManager,
    bool IsTreasurer,
    bool IsApprovedMember,
    IReadOnlyCollection<int> ManagerUserIds,
    IReadOnlyCollection<int> MemberUserIds,
    IReadOnlyCollection<int> TreasurerUserIds)
{
    public IReadOnlyCollection<string>? Capabilities { get; init; }
    public DateTimeOffset? AccessValidUntilUtc { get; init; }
    public bool IsVicePresident { get; init; }
    public bool IsSecretary { get; init; }
    public Guid? GovernanceRevisionId { get; init; }
    public IReadOnlyCollection<Guid>? GroupIds { get; init; }
}

public sealed record FoundingMemberResponse(string FullName, string Organization, string Email);

public sealed record ClubCreationApplicationResponse(
    int Id,
    int RequesterUserId,
    string RequesterName,
    string Code,
    string Name,
    string Category,
    string Description,
    string Purpose,
    string? LogoUrl,
    string ContactEmail,
    string ContactPhone,
    string FounderRole,
    string FounderOrganization,
    int FoundingMemberCount,
    IReadOnlyCollection<FoundingMemberResponse> FoundingMembers,
    bool FoundingMembersCommitted,
    string MainActivities,
    string ActivityFrequency,
    string ExpectedLocation,
    string ExpectedSchedule,
    string MajorEvents,
    string VenueSupport,
    string FundingSupport,
    string EquipmentNeeds,
    bool AdvisorNeeded,
    bool CommittedToRules,
    bool CommittedToResponsibility,
    bool CommittedToReporting,
    string Status,
    string? ReviewNote,
    string? ReviewConditions,
    string? ReviewerSignature,
    int? CreatedClubId,
    DateTimeOffset SubmittedAtUtc,
    DateTimeOffset? ReviewedAtUtc,
    int? ReviewedByUserId,
    string CampusCode = ClubReportHub.Shared.Auth.CampusCodes.Hanoi,
    Guid Version = default,
    int? ApprovedManagerUserId = null,
    string? ApprovedManagerName = null)
{
    public DiscoveryTagSelection? TagSelection { get; init; }
}

public sealed record CreateClubRequest(
    [StringLength(20)] string Code,
    [StringLength(200)] string Name,
    [StringLength(1000)] string? Description = null,
    [StringLength(255), EmailAddress] string? ContactEmail = null,
    [StringLength(20)] string? ContactPhone = null,
    [StringLength(40)] string? Category = null,
    [StringLength(1000)] string? LogoUrl = null,
    [StringLength(500)] string? ScheduleLabel = null,
    bool IsRecruiting = false,
    [StringLength(20)] string? CampusCode = null)
{
    public DiscoveryTagSelection? TagSelection { get; init; }
}

public sealed record UpdateClubRequest(
    [StringLength(200)] string? Name = null,
    [StringLength(1000)] string? Description = null,
    [StringLength(255), EmailAddress] string? ContactEmail = null,
    [StringLength(20)] string? ContactPhone = null,
    bool IsActive = true,
    [StringLength(40)] string? Category = null,
    [StringLength(1000)] string? LogoUrl = null,
    [StringLength(500)] string? ScheduleLabel = null,
    bool? IsRecruiting = null,
    [StringLength(20)] string? CampusCode = null);

public sealed record AssignManagerRequest(
    int ManagerUserId,
    [StringLength(200)] string ManagerName);

public sealed record JoinClubRequest(
    [StringLength(200)] string FullName,
    DateOnly? DateOfBirth,
    [StringLength(20)] string Gender,
    [StringLength(255), EmailAddress] string Email,
    [StringLength(40)] string PhoneNumber,
    [StringLength(500)] string? Address,
    [StringLength(1000)] string? Hobbies,
    [StringLength(1000)] string? Skills,
    [StringLength(1000)] string Reason,
    [StringLength(1000)] string? Expectations,
    [StringLength(1000)] string? Contributions,
    IReadOnlyDictionary<string, string>? AdditionalInfo,
    bool AcceptedClubRules,
    bool CommittedToParticipate,
    [StringLength(1000)] string? Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? InvitationId = null);

public sealed record ReviewClubMembershipRequest([StringLength(1000)] string? Note, Guid? ExpectedVersion = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateClubMemberProfileRequest(
    string? FullName = null,
    string? Email = null,
    string? PhoneNumber = null,
    string? Address = null,
    DateOnly? DateOfBirth = null,
    string? Gender = null);

public sealed record AssignTreasurerRequest(
    int MemberUserId,
    [StringLength(200)] string MemberName);

public sealed record FoundingMemberRequest(
    [StringLength(200)] string FullName,
    [StringLength(300)] string Organization,
    [StringLength(255), EmailAddress] string Email);

public sealed record CreateClubApplicationRequest(
    [StringLength(20)] string? Code,
    [StringLength(200)] string Name,
    [StringLength(40)] string Category,
    [StringLength(1000)] string Purpose,
    [StringLength(1000)] string Description,
    [StringLength(1000)] string? LogoUrl,
    [StringLength(200)] string FounderFullName,
    [StringLength(200)] string FounderRole,
    [StringLength(255), EmailAddress] string FounderEmail,
    [StringLength(40)] string FounderPhone,
    [StringLength(300)] string FounderOrganization,
    [Range(1, 200)] int FoundingMemberCount,
    IReadOnlyCollection<FoundingMemberRequest> FoundingMembers,
    bool FoundingMembersCommitted,
    [StringLength(2000)] string MainActivities,
    [StringLength(200)] string ActivityFrequency,
    [StringLength(500)] string? ExpectedLocation,
    [StringLength(500)] string? ExpectedSchedule,
    [StringLength(2000)] string? MajorEvents,
    [StringLength(40)] string VenueSupport,
    [StringLength(40)] string FundingSupport,
    [StringLength(1000)] string? EquipmentNeeds,
    bool AdvisorNeeded,
    bool CommittedToRules,
    bool CommittedToResponsibility,
    bool CommittedToReporting,
    [StringLength(20)] string? CampusCode = null,
    Guid? ExpectedVersion = null)
{
    public DiscoveryTagSelection? TagSelection { get; init; }
}

public sealed record ReviewClubApplicationRequest(
    [StringLength(1000)] string? Note,
    [StringLength(1000)] string? Conditions = null,
    [StringLength(200)] string? ReviewerSignature = null,
    Guid? ExpectedVersion = null,
    int? ManagerUserId = null);

// ============================================================================
// CLUB DISBAND CONTRACTS
// ============================================================================

public sealed record DisbandClubRequest(
    [Required, MaxLength(1000)] string? Reason
);

public sealed record DisbandRequestResponse(
    int Id,
    int ClubId,
    string ClubName,
    string Status,
    string? Reason,
    string? AdminNote,
    string RequesterName,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset? ReviewedAtUtc
);

public sealed record ApproveDisbandRequest(
    [Required, MaxLength(1000)] string? AdminNote
);

// ============================================================================
// CLUB OWNERSHIP TRANSFER CONTRACTS
// ============================================================================

public sealed record TransferOwnershipRequest(
    [Required] int NewOwnerUserId,
    [MaxLength(1000)] string? Reason
);

public sealed record TransferRequestResponse(
    int Id,
    int ClubId,
    string ClubName,
    string Status,
    string? Reason,
    string? AdminNote,
    string CurrentOwnerName,
    string NewOwnerName,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset? ReviewedAtUtc
);

public sealed record ApproveTransferRequest(
    [Required, MaxLength(1000)] string? AdminNote
);

public sealed record ClubMemberForTransferResponse(
    int UserId,
    string FullName,
    string Email,
    string Role,
    DateTimeOffset JoinedAtUtc
);

public sealed record MemberParticipationResponse(int? EligibleActivities, int? AttendedActivities, decimal? ParticipationRate)
{ public bool Available { get; init; } = true; }
public sealed record ClubMemberListItemResponse(int Id, int ClubId, int UserId, string FullName, string Email, string PhoneNumber, string Role, string Status, DateTimeOffset JoinedAtUtc, MemberParticipationResponse Participation)
{ public string ProfileSource { get; init; } = "application-snapshot"; }
public sealed record PagedClubMembersResponse(IReadOnlyCollection<ClubMemberListItemResponse> Items, int Page, int PageSize, int TotalItems, int TotalPages);
public sealed record MemberActivityHistoryItemResponse(int ActivityId, string Title, DateTimeOffset StartTimeUtc, string ActivityStatus, string AttendanceStatus);
public sealed record ClubMemberDetailResponse(ClubMembershipResponse Member, DateTimeOffset JoinedAtUtc, MemberParticipationResponse Participation, IReadOnlyCollection<MemberActivityHistoryItemResponse> ActivityHistory, int HistoryPage, int HistoryPageSize, int HistoryTotalItems, int HistoryTotalPages)
{
    public string ProfileSource { get; init; } = "application-snapshot";
    public ClubMembershipResponse? ApplicationSnapshot { get; init; }
    public System.Text.Json.JsonElement? CurrentProfile { get; init; }
}
public sealed record ClubMemberRosterItemResponse(int Id, int UserId, string FullName, string Email, string PhoneNumber, string Role, string Status, DateTimeOffset JoinedAtUtc);
public sealed record PagedClubMemberRosterResponse(IReadOnlyCollection<ClubMemberRosterItemResponse> Items, int Page, int PageSize, int TotalItems, int TotalPages);
public sealed record ResolveClubMemberRosterRequest(
    IReadOnlyCollection<int>? MemberIds = null,
    DateTimeOffset? JoinedOnOrBefore = null,
    IReadOnlyCollection<int>? UserIds = null);

// ============================================================================
// CLUB CATEGORY CATALOG CONTRACTS
// ============================================================================

public sealed record ClubCategoryResponse(
    int Id,
    string Code,
    string Name,
    string? Description,
    int ClubCount,
    DateTimeOffset CreatedAtUtc);

public sealed record CreateClubCategoryRequest(
    [Required, MaxLength(128)] string Name,
    [MaxLength(64)] string? Code = null,
    [MaxLength(500)] string? Description = null);

