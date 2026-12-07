using System.Data;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using Microsoft.EntityFrameworkCore;
using NotificationService.Data;
using NotificationService.Extensions;
using NotificationService.Models;
using StackExchange.Redis;

namespace NotificationService.Endpoints;

internal static class NotificationInboxEndpoints
{
    internal static void MapNotificationInbox(this RouteGroupBuilder notifications)
    {
        var inbox = notifications.MapGroup("/inbox");
        inbox.MapGet("", Get);
        inbox.MapGet("/stream", NotificationUpdates.StreamAsync);
        inbox.MapPut("/{id:int}/read", (int id, NotificationDbContext db, HttpContext http, ClubAccessClient access, CancellationToken ct)
            => MarkRead(db, http, access, id, ct));
        inbox.MapPut("/read-all", (NotificationDbContext db, HttpContext http, ClubAccessClient access, CancellationToken ct)
            => MarkRead(db, http, access, null, ct));
    }

    private static IQueryable<Notification> ForInbox(NotificationDbContext db, int userId, string[] roles) =>
        db.Notifications.AsNoTracking().Where(row => row.RecipientUserId == userId ||
            (row.RecipientUserId == null && row.RecipientRole != null && roles.Contains(row.RecipientRole)));

    private static IQueryable<int> ReadIds(NotificationDbContext db, int userId) =>
        db.NotificationReadReceipts.Where(row => row.UserId == userId).Select(row => row.NotificationId);

    private static async Task<IResult> Get(NotificationDbContext db, HttpContext http, ClubAccessClient access, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var userId = http.User.GetUserId();
        var roles = await NotificationExtensions.GetRecipientRolesAsync(http.User, access, http, ct);
        var inbox = ForInbox(db, userId, roles);
        var read = ReadIds(db, userId);
        var unreadCount = await inbox.CountAsync(row => !row.IsRead && !read.Contains(row.Id), ct);
        var rows = await inbox.OrderByDescending(row => row.CreatedAtUtc).ThenByDescending(row => row.Id).Take(100)
            .Select(row => new { Notification = row, Read = row.IsRead || read.Contains(row.Id) }).ToListAsync(ct);
        return Results.Ok(new
        {
            unreadCount,
            items = rows.Select(row => NotificationExtensions.ToResponse(row.Notification) with { IsRead = row.Read })
        });
    }

    private static async Task<IResult> MarkRead(NotificationDbContext db, HttpContext http, ClubAccessClient access, int? id, CancellationToken ct)
    {
        var userId = http.User.GetUserId();
        var roles = await NotificationExtensions.GetRecipientRolesAsync(http.User, access, http, ct);
        var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            var scope = ForInbox(db, userId, roles);
            if (id.HasValue)
            {
                scope = scope.Where(row => row.Id == id.Value);
                if (!await scope.AnyAsync(ct)) return (Found: false, Changed: false);
            }
            var read = ReadIds(db, userId);
            var ids = await scope.Where(row => !row.IsRead && !read.Contains(row.Id)).Select(row => row.Id).ToArrayAsync(ct);
            db.NotificationReadReceipts.AddRange(ids.Select(notificationId => new NotificationReadReceipt
                { UserId = userId, NotificationId = notificationId }));
            await db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
            return (Found: true, Changed: ids.Length > 0);
        });
        if (!result.Found) return Results.NotFound();
        if (result.Changed && http.RequestServices.GetService<IConnectionMultiplexer>() is { } redis)
            await NotificationUpdates.PublishAsync(redis.GetSubscriber(), [NotificationUpdates.UserChannel(userId)],
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(NotificationInboxEndpoints)));
        return Results.NoContent();
    }
}
