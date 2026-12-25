using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ActivityService.Data;
using ActivityService.Models;
using ActivityService.Services;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Backend.StabilizationTests;

public sealed partial class ActivityActionContractTests
{
    [Fact]
    public async Task ContestBatchAdvancesPastOneHundredUnawardedContests()
    {
        var options = new DbContextOptionsBuilder<ActivityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ActivityDbContext(options);
            var rows = Enumerable.Range(1, ActivityContestWorker.BatchSize + 1).Select(index => new ClubActivity
            {
                ClubId = 1,
                Title = $"Contest {index}",
                StartTimeUtc = Instant.AddDays(-2),
                EndTimeUtc = Instant.AddDays(-1),
                Status = ActivityStatuses.Completed
            }).ToArray();
            db.Activities.AddRange(rows);
            await db.SaveChangesAsync();
            db.AddRange(rows.Select(row => new ActivityContest { ActivityId = row.Id, Enabled = true }));
            await db.SaveChangesAsync();
            var first = await ActivityContestWorker.ReadBatch(db, Instant, null, default);
            Assert.Equal(100, first.Length);
            var next = await ActivityContestWorker.ReadBatch(db, Instant, first[^1], default);
            Assert.Equal(rows[^1].Id, Assert.Single(next).ActivityId);
            Assert.Equal(101, await db.Set<ActivityContest>().CountAsync(contest => contest.AwardedAt == null));
    }

    [Fact]
    public async Task ActivityApplicationDeepLinkOpensApprovedPlanOnlyInReviewerCampus()
    {
        await using var fixture = await Fixture.Create();
        var (applicationId, activityId) = await fixture.Approved();
        using var reviewer = fixture.Client(202);
        using var otherCampus = fixture.Client(203);
        var path = $"/api/activity-applications/by-activity/{activityId}";
        var data = await reviewer.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(activityId, data.GetProperty("activity").GetProperty("id").GetInt32());
        Assert.Equal(applicationId, data.GetProperty("applicationId").GetInt32());
        Assert.Equal("APPROVED", data.GetProperty("application").GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await otherCampus.GetAsync(path)).StatusCode);
    }

    [Fact]
    public void ContestCompetitionRanksPreserveAllTies()
    {
        var rows = ActivityContestStandings.Rank([(3, "Third", 10m), (2, "Tie", 20m), (1, "First", 20m)]);
        Assert.Equal(new[] { 1, 2, 3 }, rows.Select(x => x.UserId));
        Assert.Equal(new[] { 1, 1, 3 }, rows.Select(x => x.Rank));
    }

    [Theory]
    [InlineData(false, "https://forms.example.test/contest")]
    [InlineData(true, "http://forms.example.test/contest")]
    [InlineData(true, "https://user@forms.example.test/contest")]
    public async Task ApplicationRejectsAnInvalidContestSubmissionLink(bool isContest, string link)
    {
        await using var f = await Fixture.Create();
        using var manager = f.Client(200);
        var payload = JsonSerializer.SerializeToNode(Payload(isContest: isContest))!;
        payload["contestSubmissionUrl"] = link;
        using var response = await Send(manager, HttpMethod.Post, "/api/activity-applications", payload, "invalid-contest-link");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_CONTEST_SUBMISSION_URL", (await Json(response)).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApprovedContestAppliesAttendanceModeAndScopesItsSubmissionLink(bool requiresAttendance)
    {
        await using var f = await Fixture.Create();
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        using var student = f.Client(100);
        using var otherStudent = f.Client(101);
        const string submissionUrl = "https://forms.example.test/contest";
        var payload = JsonSerializer.SerializeToNode(Payload(title: "Student contest"))!;
        payload["contestSubmissionUrl"] = $" {submissionUrl} ";
        payload["contestRequiresAttendance"] = requiresAttendance;
        payload["isContest"] = true;
        payload["isInternal"] = false;
        payload["fixedActionXp"] = true;
        payload["withoutXp"] = true;
        payload["objectives"] = new JsonArray("Nộp bài thi");
        payload["mapPoint"] = requiresAttendance ? new JsonObject { ["latitude"] = 21.0, ["longitude"] = 105.0 } : null;
        var participant = payload["actions"]![0]!;
        participant["contributionRole"] = "Participant";
        participant["verificationMethod"] = requiresAttendance ? "ATTENDANCE" : "WORK_REVIEW";
        var host = participant.DeepClone();
        host["clientId"] = "host";
        host["contributionRole"] = "Leader";
        host["verificationMethod"] = "WORK_REVIEW";
        host["expectedPeople"] = 1;
        payload["actions"]!.AsArray().Add(host);
        var staffing = payload["staffing"]!.AsArray();
        staffing.RemoveAt(1);
        staffing[0]!["actionClientId"] = "host";
        foreach (var action in payload["actions"]!.AsArray()) action!["basePoints"] = 0;

        var created = await Send(manager, HttpMethod.Post, "/api/activity-applications", payload, "contest-plan-create");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var draft = await Json(created);
        Assert.Equal(requiresAttendance, draft.GetProperty("contestRequiresAttendance").GetBoolean());
        Assert.Equal(submissionUrl, draft.GetProperty("contestSubmissionUrl").GetString());
        var path = $"/api/activity-applications/{draft.GetProperty("id").GetInt32()}";
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, path + "/submit", new { expectedVersion = 1 }, "contest-plan-submit")).StatusCode);
        var review = await Send(reviewer, HttpMethod.Post, path + "/review", new { expectedVersion = 2, decision = "APPROVED" }, "contest-plan-review");
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        var approved = await Json(review);
        var id = approved.GetProperty("activityId").GetInt32();
        Assert.Equal(submissionUrl, approved.GetProperty("contestSubmissionUrl").GetString());
        var contestPath = $"/api/activities/{id}/contest";
        var management = await manager.GetFromJsonAsync<JsonElement>(contestPath);
        Assert.Equal(submissionUrl, management.GetProperty("submissionUrl").GetString());
        Assert.False(management.GetProperty("canSubmitEntry").GetBoolean());
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.FindAsync(id);
            if (!requiresAttendance) Assert.Equal("Trực tuyến", activity!.Location);
            activity!.PublicationStatus = "PUBLISHED";
            db.ActivityParticipants.Add(new ActivityParticipant { ActivityId = id, UserId = 100, FullName = "Student" });
            db.Set<ActivityContestScore>().Add(new ActivityContestScore { ActivityId = id, UserId = 100, ActionKey = "round-1", Kind = "ROUND_RESULT", Score = 30, ActorId = 200 });
            await db.SaveChangesAsync();
        });
        var prestart = await student.GetFromJsonAsync<JsonElement>(contestPath);
        Assert.True(prestart.GetProperty("hasSubmissionLink").GetBoolean());
        Assert.False(prestart.GetProperty("canSubmitEntry").GetBoolean());
        Assert.Equal(JsonValueKind.Null, prestart.GetProperty("submissionUrl").ValueKind);

        f.Clock.Utc = Instant.AddDays(1);
        var board = await student.GetFromJsonAsync<JsonElement>(contestPath);
        Assert.True(board.GetProperty("canSubmitEntry").GetBoolean());
        Assert.Equal(submissionUrl, board.GetProperty("submissionUrl").GetString());
        var unregistered = await otherStudent.GetFromJsonAsync<JsonElement>(contestPath);
        Assert.False(unregistered.GetProperty("canSubmitEntry").GetBoolean());
        Assert.Equal(JsonValueKind.Null, unregistered.GetProperty("submissionUrl").ValueKind);
        Assert.True(board.GetProperty("enabled").GetBoolean());
        Assert.Equal(requiresAttendance, board.GetProperty("requiresAttendance").GetBoolean());
        Assert.Equal(requiresAttendance ? 0 : 1, board.GetProperty("standings")[0].GetProperty("rank").GetInt32());
        if (requiresAttendance)
        {
            await f.WithDb(async db =>
            {
                db.ActivityAttendances.Add(new ActivityAttendance
                {
                    ActivityId = id, UserId = 100, FullName = "Student", AttendanceDate = DateOnly.FromDateTime(f.Clock.Utc.UtcDateTime),
                    Status = AttendanceStatuses.Present, VerificationStatus = "VERIFIED"
                });
                await db.SaveChangesAsync();
            });
            board = await student.GetFromJsonAsync<JsonElement>(contestPath);
            Assert.Equal(1, board.GetProperty("standings")[0].GetProperty("rank").GetInt32());
        }

        f.Clock.Utc = Instant.AddDays(3);
        var closed = await student.GetFromJsonAsync<JsonElement>(contestPath);
        Assert.False(closed.GetProperty("canSubmitEntry").GetBoolean());
        Assert.Equal(JsonValueKind.Null, closed.GetProperty("submissionUrl").ValueKind);
    }

    [Fact]
    public async Task ContestDeclarationLocksTypeAndSupportsScoreCorrectionAndRetries()
    {
        await using var f = await Fixture.Create();
        var (_, id) = await f.Approved(isContest: true);
        var (_, regular) = await f.Approved();
        using var manager = f.Client(200);
        using var student = f.Client(100);
        var path = $"/api/activities/{id}/contest";
        var declared = await manager.GetFromJsonAsync<JsonElement>(path);
        Assert.True(declared.GetProperty("enabled").GetBoolean());
        var regularPath = $"/api/activities/{regular}/contest";
        Assert.False((await manager.GetFromJsonAsync<JsonElement>(regularPath)).GetProperty("enabled").GetBoolean());
        await f.WithDb(async db =>
        {
            db.ActivityParticipants.AddRange(new[] { 100, 101 }.Select(user => new ActivityParticipant { ActivityId = id, UserId = user, FullName = $"Student {user}" }));
            await db.SaveChangesAsync();
        });
        var rules = new { expectedVersion = declared.GetProperty("version").GetGuid(), enabled = true, attendancePoints = 0, verifiedActionPoints = 0, maxJudgePoints = 100, prizes = Array.Empty<ContestPrize>() };
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(student, HttpMethod.Put, path, rules, "forbidden-contest")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Put, path, rules with { enabled = false }, "disable-contest")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Put, regularPath, rules with { expectedVersion = Guid.Empty }, "enable-regular")).StatusCode);
        var enabled = await Send(manager, HttpMethod.Put, path, rules, "configure-contest");
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        var version = (await Json(enabled)).GetProperty("version").GetGuid();
        var initial = await manager.GetFromJsonAsync<JsonElement>(path);
        Assert.All(initial.GetProperty("standings").EnumerateArray(), x => Assert.Equal(0, x.GetProperty("rank").GetInt32()));
        object Score(Guid v, decimal points, int user = 100) => new { expectedVersion = v, userId = user, actionKey = "round-1", kind = "ROUND_RESULT", score = points, reason = "Reviewed round one", evidence = "https://example.test/results/1" };
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(manager, HttpMethod.Post, path + "/scores", Score(version, 101), "over-limit")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(manager, HttpMethod.Post, path + "/scores", Score(version, 10, 200), "self-score")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Post, path + "/scores", Score(version, 10, 999), "unregistered")).StatusCode);
        var score = Score(version, 40);
        var scored = await Send(manager, HttpMethod.Post, path + "/scores", score, "score-one");
        Assert.Equal(HttpStatusCode.OK, scored.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, path + "/scores", score, "score-one")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Post, path + "/scores", Score(version, 60), "stale-score")).StatusCode);
        version = (await Json(scored)).GetProperty("version").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, path + "/scores", Score(version, 60), "correct-score")).StatusCode);
        var board = await manager.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(60, board.GetProperty("standings")[0].GetProperty("score").GetDecimal());
        Assert.Equal(0, board.GetProperty("standings")[1].GetProperty("rank").GetInt32());
        await f.WithDb(async db => Assert.Equal(2, await db.Set<ActivityContestScore>().CountAsync()));
    }

    [Fact]
    public async Task ContestFinalizationRequiresCompletionAndFreezesResultsWithoutCallingRewardsForNoPrizes()
    {
        await using var f = await Fixture.Create();
        var (_, id) = await f.Approved();
        await f.WithDb(async db =>
        {
            db.ActivityParticipants.Add(new ActivityParticipant { ActivityId = id, UserId = 100, FullName = "Student 100" });
            db.Add(new ActivityContest { ActivityId = id, Enabled = true });
            await db.SaveChangesAsync();
            db.Add(new ActivityContestScore { ActivityId = id, UserId = 100, Kind = "ROUND_RESULT", ActionKey = "round-1", Score = 25, ActorId = 200 });
            await db.SaveChangesAsync();
            var processor = new ActivityContestProcessor(db, new UnexpectedContestHttp(), new ConfigurationBuilder().Build());
            await processor.Process(id, Instant.AddDays(4), default);
            Assert.Null((await db.Set<ActivityContest>().SingleAsync()).FinalizedAt);
            (await db.Activities.SingleAsync()).Status = ActivityStatuses.Completed;
            await db.SaveChangesAsync();
            await processor.Process(id, Instant.AddDays(2), default);
            Assert.Null((await db.Set<ActivityContest>().SingleAsync()).FinalizedAt);
            await processor.Process(id, Instant.AddDays(4), default);
            var result = await db.Set<ActivityContest>().SingleAsync();
            Assert.NotNull(result.FinalizedAt);
            Assert.NotNull(result.AwardedAt);
            var frozen = result.ResultsJson;
            var version = result.Version;
            await processor.Process(id, Instant.AddDays(5), default);
            Assert.Equal(frozen, result.ResultsJson);
            Assert.Equal(version, result.Version);
            Assert.Equal(25, (await ActivityContestStandings.Read(db, result, default))[0].Score);
        });
    }

    private sealed class UnexpectedContestHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("A contest with no prizes must not contact the reward service.");
    }

    [Fact]
    public async Task ContestPrizeDeliveryRetriesFrozenSnapshotAfterRewardServiceFailure()
    {
        await using var f = await Fixture.Create();
        var (_, id) = await f.Approved();
        await f.WithDb(async db =>
        {
            (await db.Activities.SingleAsync()).Status = ActivityStatuses.Completed;
            var contest = new ActivityContest { ActivityId = id, Enabled = true, PrizesJson = JsonSerializer.Serialize(new[] { new ContestPrize(1, 1, Guid.NewGuid()) }) };
            db.Add(contest);
            db.ActivityParticipants.Add(new ActivityParticipant { ActivityId = id, UserId = 100, FullName = "Student 100" });
            await db.SaveChangesAsync();
            db.Add(new ActivityContestScore { ActivityId = id, UserId = 100, Kind = "QUIZ_RESULT", ActionKey = "quiz-1", Score = 15, ActorId = 200 });
            await db.SaveChangesAsync();
            var transport = new ContestDeliveryHttp(() => contest.Version, id);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Security:InternalWorkflowToken"] = "contest-test-token" }).Build();
            var processor = new ActivityContestProcessor(db, transport, config);
            await Assert.ThrowsAsync<HttpRequestException>(() => processor.Process(id, Instant.AddDays(4), default));
            Assert.NotNull(contest.FinalizedAt);
            Assert.Null(contest.AwardedAt);
            var snapshot = contest.ResultsJson;
            var version = contest.Version;
            await processor.Process(id, Instant.AddDays(5), default);
            await processor.Process(id, Instant.AddDays(6), default);
            Assert.Equal(2, transport.Attempts);
            Assert.NotNull(contest.AwardedAt);
            Assert.Equal(snapshot, contest.ResultsJson);
            Assert.Equal(version, contest.Version);
        });
    }

    [Fact]
    public async Task ContestAttendanceScoringRequiresVerifiedPresentAndRegisteredParticipant()
    {
        await using var f = await Fixture.Create();
        var (_, id) = await f.Approved();
        await f.WithDb(async db =>
        {
            var contest = new ActivityContest { ActivityId = id, Enabled = true, AttendancePoints = 5 };
            db.Add(contest);
            db.ActivityParticipants.AddRange(new[] { 100, 101, 102 }.Select(user => new ActivityParticipant { ActivityId = id, UserId = user, FullName = $"Student {user}" }));
            foreach (var user in new[] { 100, 101, 102, 999 })
                db.ActivityAttendances.Add(new ActivityAttendance { ActivityId = id, UserId = user, FullName = $"Student {user}", AttendanceDate = new DateOnly(2026, 10, 23), Status = user == 102 ? "Absent" : "Present", VerificationStatus = user == 101 ? "UNVERIFIED" : "VERIFIED" });
            await db.SaveChangesAsync();
            var result = await ActivityContestStandings.Read(db, contest, default);
            Assert.Equal(3, result.Length);
            Assert.Equal(100, result[0].UserId);
            Assert.Equal(5, result[0].Score);
            Assert.Equal(1, result[0].Rank);
            Assert.All(result.Skip(1), row => Assert.Equal(0, row.Rank));
        });
    }

    private sealed class ContestDeliveryHttp(Func<Guid> version, int activityId) : HttpMessageHandler, IHttpClientFactory
    {
        public int Attempts { get; private set; }
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("http://contest-reward.test/") };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("contest-test-token", request.Headers.GetValues("X-Internal-Workflow-Token").Single());
            Attempts++;
            return Task.FromResult(Attempts == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { activityId, version = version() }) });
        }
    }
}
