using System.Data;
using System.Text.RegularExpressions;
using ClubReportHub.Shared.Auth;
using Microsoft.EntityFrameworkCore;
using NotificationService.Data;
using NotificationService.Models;

namespace NotificationService.Endpoints;

internal static partial class MobilePushEndpoints
{
    internal static void MapMobilePush(this RouteGroupBuilder notifications)
    {
        var devices = notifications.MapGroup("/mobile-devices");
        devices.MapPut("/{id:guid}", RegisterAsync);
        devices.MapDelete("/{id:guid}", RemoveAsync);
    }

    internal sealed record Registration(string? Token);

    [GeneratedRegex(@"^(?:Expo|Exponent)PushToken\[[A-Za-z0-9_-]{1,180}\]$", RegexOptions.CultureInvariant)]
    private static partial Regex ExpoToken();

    private static async Task<IResult> RegisterAsync(Guid id, Registration request, NotificationDbContext db,
        HttpContext http, IConfiguration configuration, CancellationToken ct)
    {
        if (!configuration.GetValue<bool>("MobilePush:Enabled"))
            return Results.Problem("Máy chủ chưa bật thông báo đẩy.", statusCode: StatusCodes.Status503ServiceUnavailable);
        if (id == Guid.Empty || request.Token is not { Length: <= 200 } token || !ExpoToken().IsMatch(token))
            return Results.BadRequest(new { message = "Mã nhận thông báo của thiết bị không hợp lệ." });

        var userId = http.User.GetUserId();
        var now = DateTimeOffset.UtcNow;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            var devices = db.Set<MobilePushDevice>();
            var current = await devices.SingleOrDefaultAsync(device => device.Id == id, ct);
            var prior = await devices.SingleOrDefaultAsync(device => device.Token == token && device.Id != id, ct);
            // Expo can return an existing token after an iOS reinstall. Bind the token to one installation.
            if (prior is not null)
            {
                prior.Token = null;
                prior.ExpiresAtMs = 0;
                await db.SaveChangesAsync(ct);
            }
            if (current is null)
            {
                current = new MobilePushDevice { Id = id };
                devices.Add(current);
            }
            if (current.UserId != userId || current.Token != token || current.ExpiresAtMs <= now.ToUnixTimeMilliseconds())
            {
                current.RegistrationId = Guid.NewGuid();
                current.RegisteredAtUtc = now;
            }
            current.UserId = userId;
            current.Token = token;
            current.ExpiresAtMs = now.AddDays(30).ToUnixTimeMilliseconds();
            await db.SaveChangesAsync(ct);
            if (tx is not null) await tx.CommitAsync(ct);
        });
        return Results.NoContent();
    }

    private static async Task<IResult> RemoveAsync(Guid id, NotificationDbContext db, HttpContext http, CancellationToken ct)
    {
        var userId = http.User.GetUserId();
        await db.Set<MobilePushDevice>().Where(device => device.Id == id && device.UserId == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(device => device.Token, (string?)null)
                .SetProperty(device => device.ExpiresAtMs, 0L), ct);
        return Results.NoContent();
    }
}
