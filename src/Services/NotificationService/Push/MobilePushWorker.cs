using Microsoft.EntityFrameworkCore;
using NotificationService.Data;
using NotificationService.Models;

namespace NotificationService.Push;

internal sealed class MobilePushWorker(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<MobilePushWorker> logger) : BackgroundService
{
    private const string Send = "Send";
    private const string Receipt = "Receipt";
    private const string Done = "Done";
    private const string Failed = "Failed";
    private const int MaxAttempts = 5;
    private const int BatchSize = 8;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!configuration.GetValue<bool>("MobilePush:Enabled")) continue;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
                var expo = scope.ServiceProvider.GetRequiredService<ExpoPushClient>();
                await SendDueAsync(db, expo, DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception issue)
            {
                logger.LogWarning("Mobile push batch will retry ({ErrorType}).", issue.GetType().Name);
            }
        }
    }

    internal static async Task SendDueAsync(NotificationDbContext db, ExpoPushClient expo, DateTimeOffset now, CancellationToken ct)
    {
        var devices = db.Set<MobilePushDevice>();
        var deliveries = db.Set<MobilePushDelivery>();
        var nowMs = now.ToUnixTimeMilliseconds();
        var floor = now.AddDays(-1);
        var due = await (from notification in db.Notifications.AsNoTracking()
            join device in devices.AsNoTracking() on notification.RecipientUserId equals (int?)device.UserId
            where device.Token != null && device.ExpiresAtMs > nowMs
                && notification.CreatedAtUtc >= floor && notification.CreatedAtUtc >= device.RegisteredAtUtc
            join delivery in deliveries.AsNoTracking() on new { NotificationId = notification.Id, device.RegistrationId }
                equals new { delivery.NotificationId, delivery.RegistrationId } into states
            from delivery in states.DefaultIfEmpty()
            where ((delivery == null || delivery.State == Send) && !notification.IsRead
                    && !db.NotificationReadReceipts.Any(receipt => receipt.UserId == device.UserId && receipt.NotificationId == notification.Id)
                    && (delivery == null || delivery.NextAttemptAtMs <= nowMs))
                || (delivery != null && delivery.State == Receipt && delivery.NextAttemptAtMs <= nowMs)
            orderby notification.Id, device.Id
            select new { NotificationId = notification.Id, device.RegistrationId, device.Token, State = delivery == null ? null : delivery.State })
            .Take(BatchSize).ToListAsync(ct);

        foreach (var row in due)
        {
            var identity = deliveries.Where(delivery => delivery.NotificationId == row.NotificationId && delivery.RegistrationId == row.RegistrationId);
            if (row.State is null)
            {
                var created = new MobilePushDelivery { NotificationId = row.NotificationId, RegistrationId = row.RegistrationId };
                db.Add(created);
                try { await db.SaveChangesAsync(ct); }
                catch (DbUpdateException)
                {
                    db.Entry(created).State = EntityState.Detached;
                    if (!await identity.AnyAsync(ct)) throw;
                }
                db.Entry(created).State = EntityState.Detached;
            }
            // A conditional update is the lease. Concurrent service replicas cannot both claim a row.
            var claimed = await identity.Where(delivery => (delivery.State == Send || delivery.State == Receipt) && delivery.NextAttemptAtMs <= nowMs)
                .ExecuteUpdateAsync(setters => setters.SetProperty(delivery => delivery.NextAttemptAtMs, now.AddMinutes(2).ToUnixTimeMilliseconds())
                    .SetProperty(delivery => delivery.Attempts, delivery => delivery.Attempts + 1), ct);
            if (claimed == 0) continue;

            var current = await identity.SingleAsync(ct);
            var device = devices.Where(device => device.RegistrationId == row.RegistrationId
                && device.Token == row.Token && device.ExpiresAtMs > nowMs);
            try
            {
                if (!await device.AnyAsync(ct)) current.State = Failed;
                else if (current.State == Send)
                {
                    var ticket = await expo.SendAsync(row.Token!, row.NotificationId, ct);
                    if (ticket.Status == "ok" && ticket.ReceiptId is not null)
                    {
                        current.State = Receipt;
                        current.ReceiptId = ticket.ReceiptId;
                        current.Attempts = 0;
                        current.NextAttemptAtMs = now.AddMinutes(15).ToUnixTimeMilliseconds();
                    }
                    else await HandleErrorAsync(ticket.ErrorCode, device, current, now, ct);
                }
                else
                {
                    var receipt = await expo.ReceiptAsync(current.ReceiptId!, ct);
                    if (receipt is null) Retry(current, now);
                    else if (receipt.Status == "ok") current.State = Done;
                    else await HandleErrorAsync(receipt.ErrorCode, device, current, now, ct);
                }
            }
            catch (Exception issue) when (!ct.IsCancellationRequested && (issue is HttpRequestException or TaskCanceledException
                    or System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException))
            {
                Retry(current, now);
            }
            await db.SaveChangesAsync(ct);
            db.Entry(current).State = EntityState.Detached;
        }
    }

    private static async Task HandleErrorAsync(string? code, IQueryable<MobilePushDevice> device, MobilePushDelivery delivery,
        DateTimeOffset now, CancellationToken ct)
    {
        if (code == "DeviceNotRegistered")
        {
            await device.ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Token, (string?)null)
                .SetProperty(row => row.ExpiresAtMs, 0L), ct);
            delivery.State = Failed;
        }
        else if (code is "MessageTooBig" or "MismatchSenderId" or "InvalidCredentials") delivery.State = Failed;
        else Retry(delivery, now);
    }

    private static void Retry(MobilePushDelivery delivery, DateTimeOffset now)
    {
        if (delivery.Attempts >= MaxAttempts) delivery.State = Failed;
        else delivery.NextAttemptAtMs = now.AddMinutes(1 << delivery.Attempts).ToUnixTimeMilliseconds();
    }
}
