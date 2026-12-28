using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AdminService.Data;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using Microsoft.EntityFrameworkCore;
namespace AdminService.Services;

public sealed class CampusRewardService(AdminDbContext db, IHttpClientFactory clients, IConfiguration config,
    CurrentUserProfileClient profiles, StudentExperienceSourceClient sources, ClubExperienceAuthorityClient clubs, SchoolAccountClient accounts)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<CampusActivityRewardProof?> ActivityAsync(int id, CancellationToken ct)
    {
        var secret = config["Security:InternalWorkflowToken"];
        if (string.IsNullOrWhiteSpace(secret)) throw new HttpRequestException("Reward proof authority is unavailable.");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/internal/campus-rewards/activities/{id}");
        request.Headers.Add("X-Internal-Workflow-Token", secret);
        using var response = await clients.CreateClient("ExperienceActivity").SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var proof = await response.Content.ReadFromJsonAsync<CampusActivityRewardProof>(ct);
        if (proof is null || proof.ActivityId != id || proof.VerifiedUsers.Any(x => x <= 0)
            || proof.Standings.Any(x => x.UserId <= 0 || x.Rank <= 0)
            || proof.Standings.Select(x => x.UserId).Distinct().Count() != proof.Standings.Count)
            throw new HttpRequestException("Invalid activity reward proof.");
        return proof;
    }
    public async Task<string?> ValidateRuleAsync(CampusReward rule, CancellationToken ct)
    {
        if (rule.Condition == CampusRewardTag.Condition)
            return CampusRewardTag.Normalize(rule.ActivityTag) is not null && rule.CampusCode != "GLOBAL" ? null : "ACTIVITY_TAG_INVALID";
        if (rule.Condition == "QUEST_COMPLETED")
            return await db.Quests.AnyAsync(x => x.Id == rule.QuestId && x.SemesterCode == rule.SemesterId
                && (x.CampusCode == rule.CampusCode || x.CampusCode == "GLOBAL") && x.CriteriaSnapshotJson != null, ct) ? null : "QUEST_RULE_UNAVAILABLE";
        var activity = await ActivityAsync(rule.ActivityId!.Value, ct);
        if (activity is null || activity.SemesterId != rule.SemesterId || activity.CampusCode != rule.CampusCode) return "ACTIVITY_SCOPE_MISMATCH";
        return rule.Condition == "CONTEST_RANK" && !activity.ContestEnabled ? "CONTEST_MUST_BE_ENABLED" : null;
    }
    public async Task<int> ReconcileAsync(Guid rewardId, CancellationToken ct)
    {
        var rule = await db.Set<CampusReward>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == rewardId, ct);
        var reward = await db.Set<ClubReward>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == rewardId, ct);
        if (rule is null || reward is not { Status: "PUBLISHED" }) return 0;
        var candidates = new Dictionary<int, string>();
        if (rule.Condition == "QUEST_COMPLETED")
        {
            var participants = await db.QuestParticipants.AsNoTracking().Where(x => x.QuestId == rule.QuestId && x.Status == "Completed"
                && db.QuestCompletionRecords.Any(r => r.ParticipantId == x.Id && r.CriteriaVersion == x.CriteriaVersion)).ToArrayAsync(ct);
            foreach (var participant in participants)
            {
                var snapshot = StudentQuestService.Snapshot(participant);
                if (snapshot is null || snapshot.SemesterId != rule.SemesterId) continue;
                var proof = await StudentQuestService.ProofAsync(participant, db, sources, ct);
                if (proof.SourcesAvailable && proof.Ids.Count >= snapshot.Criteria.MinimumVerifiedContributions && proof.Points >= snapshot.Criteria.MinimumAllocatedPoints)
                    candidates[participant.StudentUserId] = JsonSerializer.Serialize(new { participantId = participant.Id, participant.CriteriaVersion, proof.Revision, contributions = proof.Ids }, Json);
            }
        }
        else if (rule.Condition == CampusRewardTag.Condition)
        {
            await CollectTaggedAttendanceAsync(rule, reward.CreatedBy, candidates, ct);
        }
        else
        {
            var proof = await ActivityAsync(rule.ActivityId!.Value, ct);
            if (proof is null || !proof.Available || proof.SemesterId != rule.SemesterId || proof.CampusCode != rule.CampusCode) return 0;
            if (rule.Condition == "ACTIVITY_ATTENDANCE")
                foreach (var user in proof.VerifiedUsers.Distinct()) candidates[user] = JsonSerializer.Serialize(new { proof.ActivityId, verifiedAttendance = true }, Json);
            else if (proof.ContestEnabled && proof.ContestVersion is not null && proof.FinalizedAt <= DateTimeOffset.UtcNow)
                foreach (var winner in proof.Standings.Where(x => x.Rank >= rule.FromRank && x.Rank <= rule.ToRank))
                    candidates[winner.UserId] = JsonSerializer.Serialize(new { proof.ActivityId, proof.ContestVersion, proof.FinalizedAt, winner.Rank }, Json);
        }
        var awarded = 0;
        foreach (var batch in candidates.Keys.OrderBy(x => x).Chunk(100))
        {
            if (rule.Condition == CampusRewardTag.Condition)
            {
                var received = await db.Set<CampusRewardGrant>()
                    .Where(x => x.RewardId == rule.Id && batch.Contains(x.UserId)).Select(x => x.UserId).ToArrayAsync(ct);
                var eligible = await accounts.UsersAsync(batch.Except(received), ct);
                foreach (var student in eligible.Where(x => x.IsStudent && x.IsActive && !x.IsLocked && x.CampusCode == rule.CampusCode).OrderBy(x => x.UserId))
                    awarded += await GrantAsync(rule.Id, student.UserId, candidates[student.UserId], ct);
                continue;
            }

            var people = await profiles.GetAsync(batch, ct);
            foreach (var user in batch)
            {
                if (!people.TryGetValue(user, out var profile) || !profile.IsActive || profile.IsLocked
                    || rule.CampusCode != "GLOBAL" && profile.CampusCode != rule.CampusCode) continue;
                awarded += await GrantAsync(rule.Id, user, candidates[user], ct);
            }
        }
        return awarded;
    }
    private async Task CollectTaggedAttendanceAsync(CampusReward rule, int authorId, Dictionary<int, string> candidates, CancellationToken ct)
    {
        var tag = CampusRewardTag.Normalize(rule.ActivityTag);
        if (tag is null || rule.CampusCode == "GLOBAL") return;
        var secret = config["Security:InternalWorkflowToken"];
        if (string.IsNullOrWhiteSpace(secret)) throw new HttpRequestException("Reward proof authority is unavailable.");
        var semesterId = await db.Semesters.Where(x => x.SemesterCode == rule.SemesterId)
            .Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
        var semesters = semesterId.HasValue ? new[] { rule.SemesterId, semesterId.Value.ToString("D") } : [rule.SemesterId];
        var clubScope = await clubs.StudentScopeAsync(authorId, rule.CampusCode, ct);
        var clubIds = clubScope.Clubs.Where(x => x.CampusCode == rule.CampusCode).Select(x => x.ClubId).Distinct().ToArray();
        using var client = clients.CreateClient("ExperienceActivity");
        for (var cursor = 0; ;)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/internal/campus-rewards/tagged-attendance")
            {
                Content = JsonContent.Create(new TaggedRewardAttendanceQuery(rule.CampusCode, semesters, tag, clubIds, cursor))
            };
            request.Headers.Add("X-Internal-Workflow-Token", secret);
            using var response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<TaggedRewardAttendancePage>(ct)
                ?? throw new HttpRequestException("Invalid tagged reward proof.");
            if (page.NextActivityId == 0 && page.Items.Length == 0) return;
            if (page.NextActivityId <= cursor || page.Items.Any(x => x.ActivityId <= cursor || x.ActivityId > page.NextActivityId || x.UserId <= 0))
                throw new HttpRequestException("Invalid tagged reward cursor.");
            foreach (var checkIn in page.Items.OrderBy(x => x.ActivityId))
            {
                if (candidates.ContainsKey(checkIn.UserId)) continue;
                candidates[checkIn.UserId] = JsonSerializer.Serialize(new
                {
                    checkIn.ActivityId, verifiedAttendance = true, activityTag = tag
                }, Json);
            }
            cursor = page.NextActivityId;
        }
    }

    private Task<int> GrantAsync(Guid id, int user, string proof, CancellationToken ct) => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
    {
        db.ChangeTracker.Clear();
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
        var rule = await db.Set<CampusReward>().AsNoTracking().SingleAsync(x => x.Id == id, ct);
        var reward = await db.Set<ClubReward>().AsNoTracking().SingleAsync(x => x.Id == id, ct);
        if (reward.Status != "PUBLISHED" || await db.Set<CampusRewardGrant>().AnyAsync(x => x.RewardId == id && x.UserId == user, ct)
            || rule.GetStockLimit() is int stock && await db.Set<CampusRewardGrant>().CountAsync(x => x.RewardId == id, ct) >= stock) return 0;
        var ids = JsonSerializer.Deserialize<Guid[]>(reward.GrantIdsJson) ?? [];
        if (ids.Length == 0 || ids.Distinct().Count() != ids.Length || await db.Set<ClubCosmeticDefinition>().CountAsync(x => ids.Contains(x.Id) && x.ClubId == 0, ct) != ids.Length)
            throw new InvalidOperationException("Invalid school cosmetic definition.");
        var owned = await db.Set<ClubCosmeticOwnership>().Where(x => x.UserId == user && ids.Contains(x.CosmeticId)).Select(x => x.CosmeticId).ToArrayAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var receipt = await db.Set<ClubRewardRedemption>().SingleOrDefaultAsync(x => x.RewardId == id && x.UserId == user, ct);
        if (receipt is null)
        {
            receipt = new()
            {
                RewardId = id,
                UserId = user,
                ClubId = 0,
                Amount = 0,
                RewardLabel = reward.Label,
                RewardVersion = reward.Version,
                GrantIdsJson = reward.GrantIdsJson,
                PolicyVersion = "CAMPUS_CONDITION_V1",
                WalletVersion = Guid.NewGuid(),
                CreatedAt = now
            }; db.Add(receipt);
        }
        db.AddRange(ids.Except(owned).Select(cosmetic => new ClubCosmeticOwnership { UserId = user, CosmeticId = cosmetic, ReceiptId = receipt.Id, AcquiredAt = now }));
        db.Add(new CampusRewardGrant { RewardId = id, UserId = user, ReceiptId = receipt.Id, ProofJson = proof, AwardedAt = now });
        await db.SaveChangesAsync(ct); if (transaction is not null) await transaction.CommitAsync(ct); return 1;
    });
}
public sealed class CampusRewardWorker(IServiceScopeFactory scopes, ILogger<CampusRewardWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
                var ids = await (from rule in db.Set<CampusReward>()
                                 join reward in db.Set<ClubReward>() on rule.Id equals reward.Id
                                 where reward.Status == "PUBLISHED"
                                 select rule.Id).ToArrayAsync(stoppingToken);
                foreach (var id in ids)
                {
                    try { using var rewardScope = scopes.CreateScope(); await rewardScope.ServiceProvider.GetRequiredService<CampusRewardService>().ReconcileAsync(id, stoppingToken); }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(ex, "School reward {RewardId} will retry", id); }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(ex, "School reward worker will retry"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
