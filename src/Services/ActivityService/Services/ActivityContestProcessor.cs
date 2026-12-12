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
                if (await db.Set<ActivityContestSubmission>().AnyAsync(submission => submission.ActivityId == activityId
                    && submission.GradedAtUtc == null && db.ActivityParticipants.Any(participant => participant.ActivityId == activityId
                        && participant.UserId == submission.UserId && participant.CancelledAtUtc == null), ct)) return;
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
    internal const int BatchSize = 100;

    internal static async Task<ContestCursor[]> ReadBatch(
        ActivityDbContext db, DateTimeOffset now, ContestCursor? after, CancellationToken ct)
    {
        var pending = db.Set<ActivityContest>().AsNoTracking().Where(contest => contest.Enabled && contest.AwardedAt == null)
            .Join(db.Activities.Where(activity => activity.Status == ActivityStatuses.Completed && activity.EndTimeUtc <= now),
                contest => contest.ActivityId, activity => activity.Id, (contest, activity) => new { contest.ActivityId, activity.EndTimeUtc });
        if (after is not null)
            pending = pending.Where(row => row.EndTimeUtc > after.EndTimeUtc ||
                (row.EndTimeUtc == after.EndTimeUtc && row.ActivityId > after.ActivityId));
        return await pending.OrderBy(row => row.EndTimeUtc).ThenBy(row => row.ActivityId).Take(BatchSize)
            .Select(row => new ContestCursor(row.ActivityId, row.EndTimeUtc)).ToArrayAsync(ct);
    }

    internal sealed record ContestCursor(int ActivityId, DateTimeOffset EndTimeUtc);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        ContestCursor? after = null;
        do
        {
            try
            {
                ContestCursor[] batch;
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
                    var now = clock.GetUtcNow();
                    batch = await ReadBatch(db, now, after, ct);
                    if (batch.Length == 0 && after is not null) batch = await ReadBatch(db, now, null, ct);
                }
                // Progress through the queue even when individual contests await verification or retry.
                after = batch.Length == BatchSize ? batch[^1] : null;
                foreach (var row in batch)
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        await scope.ServiceProvider.GetRequiredService<ActivityContestProcessor>().Process(row.ActivityId, clock.GetUtcNow(), ct);
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested) { logger.LogError(e, "Contest {ActivityId} will retry finalization or prize delivery.", row.ActivityId); }
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { logger.LogError(e, "Contest worker will retry."); }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}
