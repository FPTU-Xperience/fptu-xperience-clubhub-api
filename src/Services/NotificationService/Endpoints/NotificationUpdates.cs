using System.Threading.Channels;
using ClubReportHub.Shared.Auth;
using Microsoft.AspNetCore.Http.Features;
using NotificationService.Extensions;
using StackExchange.Redis;

namespace NotificationService.Endpoints;

internal static class NotificationUpdates
{
    internal static string UserChannel(int id) => $"notifications:inbox:user:{id}";
    internal static string RoleChannel(string role, string? campus = null) => campus is null
        ? $"notifications:inbox:role:{role.ToUpperInvariant()}"
        : $"notifications:inbox:role:{role.ToUpperInvariant()}:{campus}";

    internal static async Task PublishAsync(ISubscriber redis, IEnumerable<string> channels, ILogger logger)
    {
        try
        {
            await Task.WhenAll(channels.Distinct().Select(channel => redis.PublishAsync(RedisChannel.Literal(channel), "1")));
        }
        catch (RedisException ex)
        {
            // The durable inbox remains authoritative. Reconnecting clients reload it.
            logger.LogWarning(ex, "Could not publish a notification inbox update.");
        }
    }

    internal static async Task StreamAsync(HttpContext http, ClubAccessClient access, ILoggerFactory logs, CancellationToken ct)
    {
        if (http.RequestServices.GetService<IConnectionMultiplexer>() is not { } redis)
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        var roles = await NotificationExtensions.GetRecipientRolesAsync(http.User, access, http, ct);
        var roleChannels = roles.Select(role => RoleChannel(role));
        if (roles.Contains(AuthRoles.StudentAffairsAdmin) && NotificationExtensions.RecipientCampus(http.User) is { } campus)
            roleChannels = roleChannels.Append(RoleChannel(AuthRoles.StudentAffairsAdmin, campus));
        var channels = roleChannels.Append(UserChannel(http.User.GetUserId())).Distinct()
            .Select(RedisChannel.Literal).ToArray();
        var updates = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        void OnUpdate(RedisChannel channel, RedisValue value) => updates.Writer.TryWrite(true);

        var subscriber = redis.GetSubscriber();
        var subscribed = new List<RedisChannel>(channels.Length);
        try
        {
            foreach (var channel in channels)
            {
                subscribed.Add(channel);
                await subscriber.SubscribeAsync(channel, OnUpdate).WaitAsync(ct);
            }

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var limit = TimeSpan.FromMinutes(2);
            if (long.TryParse(http.User.FindFirst("exp")?.Value, out var expiry))
            {
                var remaining = DateTimeOffset.FromUnixTimeSeconds(expiry) - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                if (remaining < limit) limit = remaining;
            }
            lifetime.CancelAfter(limit);

            http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-store, no-transform";
            http.Response.Headers["X-Accel-Buffering"] = "no";

            await WriteAsync(http.Response, "event: inbox\ndata: {}\n\n", lifetime.Token);
            using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(15));
            var tick = heartbeat.WaitForNextTickAsync(lifetime.Token).AsTask();
            var update = updates.Reader.ReadAsync(lifetime.Token).AsTask();
            while (!lifetime.IsCancellationRequested)
            {
                if (await Task.WhenAny(update, tick) == update)
                {
                    await update;
                    await WriteAsync(http.Response, "event: inbox\ndata: {}\n\n", lifetime.Token);
                    update = updates.Reader.ReadAsync(lifetime.Token).AsTask();
                }
                else
                {
                    await tick;
                    await WriteAsync(http.Response, ": heartbeat\n\n", lifetime.Token);
                    tick = heartbeat.WaitForNextTickAsync(lifetime.Token).AsTask();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (RedisException ex)
        {
            logs.CreateLogger(nameof(NotificationUpdates)).LogWarning(ex, "Notification stream subscription failed.");
            if (!http.Response.HasStarted) http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
        finally
        {
            foreach (var channel in subscribed)
            {
                try { await subscriber.UnsubscribeAsync(channel, OnUpdate, CommandFlags.FireAndForget); }
                catch (RedisException ex)
                {
                    logs.CreateLogger(nameof(NotificationUpdates)).LogDebug(ex, "Notification subscription cleanup failed.");
                }
            }
        }
    }

    private static async Task WriteAsync(HttpResponse response, string frame, CancellationToken ct)
    {
        await response.WriteAsync(frame, ct);
        await response.Body.FlushAsync(ct);
    }
}
