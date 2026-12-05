namespace AdminService.Data;

public sealed class ProfileAvatarFrame
{
    public int UserId { get; set; }
    public string FrameId { get; set; } = "none";
    public Guid Version { get; set; }
}
