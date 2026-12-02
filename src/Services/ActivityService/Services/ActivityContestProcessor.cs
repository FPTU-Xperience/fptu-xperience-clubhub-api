using System.Data;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Data;
using ActivityService.Models;
using Microsoft.EntityFrameworkCore;

namespace ActivityService.Services;

public sealed class ActivityContestProcessor(ActivityDbContext db, IHttpClientFactory clients, IConfiguration configuration)
{
    public async Task Process(int activityId, DateTimeOffset now, CancellationToken ct)
    {
        var deliver = false;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            var row = await db.Set<ActivityContest>().SingleAsync(x => x.ActivityId == activityId, ct);
            var activity = await db.Activities.SingleAsync(x => x.Id == activityId, ct);
            if (!row.Enabled || row.AwardedAt.HasValue || activity.Status != ActivityStatuses.Completed || activity.EndTimeUtc > now) return;
            if (!row.FinalizedAt.HasValue)
            {
                if (row.VerifiedActionPoints > 0 && await db.Set<ActivityActionCompletion>().AnyAsync(x => x.ActivityId == activityId && x.Status == "PENDING", ct)) return;
                row.ResultsJson = JsonSerializer.Serialize(await ActivityContestStandings.Read(db, row, ct));
                row.FinalizedAt = now; row.Version = Guid.NewGuid();
                await db.SaveChangesAsync(ct);
            }
            if (transaction is not null) await transaction.CommitAsync(ct);
            deliver = true;
        });
        if (!deliver) return;
        var contest = await db.Set<ActivityContest>().SingleAsync(x => x.ActivityId == activityId, ct);
        if (!contest.Enabled || contest.FinalizedAt is null || contest.AwardedAt.HasValue) return;
        if (contest.PrizesJson != "[]")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"api/internal/contests/{activityId}/grant");
            request.Headers.Add("X-Internal-Workflow-Token", configuration["Security:InternalWorkflowToken"]);
            using var response = await clients.CreateClient("ContestRewards").SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var receipt = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (receipt.GetProperty("activityId").GetInt32() != activityId || receipt.GetProperty("version").GetGuid() != contest.Version)
                throw new HttpRequestException("The contest reward receipt does not match the final results.");
        }
        contest.AwardedAt = now;
        await db.SaveChangesAsync(ct);
    }
}

public sealed class ActivityContestWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<ActivityContestWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        do
        {
            try
            {
                int[] ids;
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
                    var now = clock.GetUtcNow();
                    ids = await db.Set<ActivityContest>().AsNoTracking().Where(x => x.Enabled && x.AwardedAt == null)
                        .Join(db.Activities.Where(x => x.Status == ActivityStatuses.Completed && x.EndTimeUtc <= now),
                            x => x.ActivityId, x => x.Id, (contest, activity) => new { contest.ActivityId, activity.EndTimeUtc })
                        .OrderBy(x => x.EndTimeUtc).ThenBy(x => x.ActivityId).Select(x => x.ActivityId).Take(100).ToArrayAsync(ct);
                }
                foreach (var id in ids)
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        await scope.ServiceProvider.GetRequiredService<ActivityContestProcessor>().Process(id, clock.GetUtcNow(), ct);
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested) { logger.LogError(e, "Contest {ActivityId} will retry finalization or prize delivery.", id); }
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { logger.LogError(e, "Contest worker will retry."); }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}
