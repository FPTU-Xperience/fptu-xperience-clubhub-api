using System.ComponentModel.DataAnnotations;

namespace ClubService.Models;

public sealed class Club
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = ClubCategories.Other;
    public string? TagSelectionJson { get; set; }
    public string CampusCode { get; set; } = ClubReportHub.Shared.Auth.CampusCodes.Hanoi;
    public string Description { get; set; } = string.Empty;
    [MaxLength(160)] public string Tagline { get; set; } = string.Empty;
    [MaxLength(3000)] public string MembershipRequirements { get; set; } = string.Empty;
    [MaxLength(12000)] public string Rules { get; set; } = string.Empty;
    [MaxLength(500)] public string WebsiteUrl { get; set; } = string.Empty;
    [MaxLength(500)] public string SocialUrl { get; set; } = string.Empty;
    public string? LogoUrl { get; set; }
    public string? CoverImageUrl { get; set; }
    public string ContactEmail { get; set; } = string.Empty;
    public string ContactPhone { get; set; } = string.Empty;
    public string? ScheduleLabel { get; set; }
    public string? ScheduleJson { get; set; }
    [MaxLength(500)] public string ExpectedLocation { get; set; } = string.Empty;
    [MaxLength(2000)] public string MajorEvents { get; set; } = string.Empty;
    [MaxLength(1000)] public string EquipmentNeeds { get; set; } = string.Empty;
    public bool AdvisorNeeded { get; set; }
    public bool IsRecruiting { get; set; } = false;
    public bool IsActive { get; set; } = true;
    public DateTimeOffset? PausedAtUtc { get; set; }
    [MaxLength(1000)] public string? PausedReason { get; set; }
    [ConcurrencyCheck]
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeletedAtUtc { get; set; }
    public int? DeletedByUserId { get; set; }
    public ICollection<ClubManagerAssignment> ManagerAssignments { get; set; } = [];
    public ICollection<ClubMembership> Memberships { get; set; } = [];
}
