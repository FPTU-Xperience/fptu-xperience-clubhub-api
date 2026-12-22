namespace NotificationService.Models;

public sealed class MobilePushDevice
{
    public Guid Id { get; set; }
    public int UserId { get; set; }
    public Guid RegistrationId { get; set; }
    public string? Token { get; set; }
    public DateTimeOffset RegisteredAtUtc { get; set; }
    public long ExpiresAtMs { get; set; }
}

public sealed class MobilePushDelivery
{
    public int NotificationId { get; set; }
    public Guid RegistrationId { get; set; }
    public string State { get; set; } = "Send";
    public string? ReceiptId { get; set; }
    public int Attempts { get; set; }
    public long NextAttemptAtMs { get; set; }
}
