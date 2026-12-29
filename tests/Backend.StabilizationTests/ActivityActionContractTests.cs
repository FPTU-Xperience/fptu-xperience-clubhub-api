using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ActivityService.Contracts;
using ActivityService.Data;
using ActivityService.Endpoints;
using ActivityService.Infrastructure;
using ActivityService.Models;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Experience;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;

namespace Backend.StabilizationTests;

public sealed partial class ActivityActionContractTests
{
    private const string SigningKey = "ActivityActionTests-Only-Long-Signing-Key-2026-Not-Production";
    private const string TransparentPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACklEQVR4nGNgAAAAAgABSK+kcQAAAABJRU5ErkJggg==";
    private static readonly Guid CampusPolicyVersion = Guid.Parse("04040404-0404-0404-0404-040404040404");
    private static readonly DateTimeOffset Instant = new(2026, 10, 22, 8, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public async Task FixedClosingReportFreezesObjectiveResultsAndQueuesOnlyVerifiedActionXp(int attendanceXp)
    {
        await using var f = await Fixture.Create();
        var (_, activityId) = await f.Approved();
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.SingleAsync();
            var form = await db.Set<ActivityApplication>().SingleAsync();
            var plan = JsonSerializer.Deserialize<ActivityApplicationInput>(form.ContentJson, ActivityActionHelpers.Json)!;
            form.ContentJson = JsonSerializer.Serialize(plan with { Objectives = ["Prototype", "Presentation"] }, ActivityActionHelpers.Json);
            activity.Status = ActivityStatuses.Completed;
            activity.UpdatedAtUtc = Instant;
            activity.FundingReservationId = Guid.NewGuid();
            activity.RawBudget = 67;
            var policy = new ExperiencePolicyReference(CampusPolicyVersion, "P_B_R_Q_K_V1", "FA2026", null, null, "APPROVED", "PROJECT", 4, "REVERSE");
            activity.ScoringSnapshotJson = JsonSerializer.Serialize(new ExperienceSourceSnapshot(activityId, 1, 0, "FA2026", "Workshop",
                Instant.AddDays(-2), Instant, activity.Version, Guid.Empty, "CLOSED", false,
                new ContributionAttributes("T1", "Participant", "Club", "None", [new("Academic", 1)]), policy)
            { FundingReservationId = activity.FundingReservationId, UsesFixedActionXp = true }, ActivityActionHelpers.Json);
            var session = new ActivitySession { ActivityId = activityId, SemesterId = "FA2026", SeriesId = Guid.NewGuid(), Status = "CLOSED" };
            db.Sessions.Add(session);
            var workRule = await db.Set<ActivityActionRule>().SingleAsync();
            var assignments = new[]
            {
                new ActivityStaffAssignment { ActivityId = activityId, ActionRuleId = workRule.Id, UserId = 901, AssignmentKind = "HOST" },
                new ActivityStaffAssignment { ActivityId = activityId, ActionRuleId = workRule.Id, UserId = 902, AssignmentKind = "STAFF" }
            };
            db.AddRange(assignments);
            var checkIn = plan.Actions![0] with { ClientId = "check-in", Name = "Check-in", BasePoints = attendanceXp, VerificationMethod = "ATTENDANCE", ExpectedPeople = 1 };
            db.Add(new ActivityActionRule { ActivityId = activityId, ClientId = checkIn.ClientId,
                DefinitionJson = JsonSerializer.Serialize(checkIn, ActivityActionHelpers.Json) });
            await db.SaveChangesAsync();
            db.ActivityAttendances.AddRange(new[] { 100, 101, 102 }.Select(userId => new ActivityAttendance
            {
                ActivityId = activityId, SessionId = session.Id, UserId = userId, AttendanceDate = DateOnly.FromDateTime(Instant.UtcDateTime),
                Status = AttendanceStatuses.Present, CheckedInAtUtc = Instant.AddHours(-1),
                VerificationStatus = userId == 101 ? "UNVERIFIED" : "VERIFIED"
            }));
            db.AddRange(assignments.Select(row => new ActivityActionCompletion
            {
                ActivityId = activityId, AssignmentId = row.Id, ActionRuleId = row.ActionRuleId, UserId = row.UserId,
                Status = row.AssignmentKind == "HOST" ? "VERIFIED" : "PENDING", VerifiedAt = Instant.AddHours(-1), OccurrenceKey = "work"
            }));
            await db.SaveChangesAsync();
        });
        var path = $"/api/activities/{activityId}/closing-report";
        var submitted = await Send(manager, HttpMethod.Post, path, new { summary = "Reviewed result", achievedObjectiveIndexes = new[] { 0 } }, "checklist");
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var version = (await Json(submitted)).GetProperty("version").GetGuid();
        var preview = (await Json(await reviewer.GetAsync(path))).GetProperty("xpProposal");
        Assert.Equal(67m, preview.GetProperty("budget").GetDecimal());
        Assert.Equal(attendanceXp == 0 ? 50m : 84m, preview.GetProperty("proposed").GetDecimal());
        Assert.Equal(attendanceXp == 0 ? 0m : 17m, preview.GetProperty("shortfall").GetDecimal());
        var approved = await Send(reviewer, HttpMethod.Post, $"{path}/approve", new { expectedVersion = version }, "fixed-approve-report");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var report = (await Json(await reviewer.GetAsync(path))).GetProperty("report").GetProperty("objectives");
        Assert.True(report[0].GetProperty("achieved").GetBoolean());
        Assert.False(report[1].GetProperty("achieved").GetBoolean());
        await f.WithDb(async db =>
        {
            var awards = (await db.OutboxMessages.Where(x => x.EventType == ExperienceRoutingKeys.ClosingDutyXp).ToArrayAsync())
                .Select(x => JsonSerializer.Deserialize<ClosingDutyXpEvent>(x.Payload, ActivityActionHelpers.Json)!).OrderBy(x => x.UserId).ToArray();
            Assert.Equal(attendanceXp == 0 ? [901] : new[] { 100, 102, 901 }, awards.Select(x => x.UserId));
            Assert.Equal(attendanceXp == 0 ? [50m] : new decimal?[] { 17, 17, 50 }, awards.Select(x => x.Source.FixedRawPoints));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingReportReleasesAttendanceXpOnlyForConfirmedOutsideParticipants(bool withoutXp)
    {
        await using var f = await Fixture.Create();
        var (_, id) = await f.Approved();
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        var ids = new Dictionary<int, Guid>();
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.SingleAsync();
            if (withoutXp)
            {
                var application = await db.Set<ActivityApplication>().SingleAsync();
                var plan = JsonSerializer.Deserialize<ActivityApplicationInput>(application.ContentJson, ActivityActionHelpers.Json)!;
                application.ContentJson = JsonSerializer.Serialize(plan with { WithoutXp = true }, ActivityActionHelpers.Json);
            }
            activity.Status = ActivityStatuses.Completed;
            activity.UpdatedAtUtc = Instant;
            var session = new ActivitySession { ActivityId = id, SemesterId = "FA2026", SeriesId = Guid.NewGuid() };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
            foreach (var userId in new[] { 100, 101, 102, 103 })
            {
                var attendance = new ActivityAttendance
                {
                    ActivityId = id,
                    SessionId = session.Id,
                    UserId = userId,
                    FullName = $"Student {userId}",
                    AttendanceDate = DateOnly.FromDateTime(Instant.UtcDateTime),
                    VerificationStatus = "VERIFIED"
                };
                db.ActivityAttendances.Add(attendance);
                if (userId != 103) db.Add(new ActivityFinalRole
                {
                    ActivityId = id,
                    UserId = userId,
                    Role = userId == 102 ? "HOST" : "PARTICIPANT",
                    Version = Guid.NewGuid(),
                    ConfirmedAtUtc = Instant,
                    DisplayName = attendance.FullName
                });
                await db.SaveChangesAsync();
                var source = new ExperienceSourceSnapshot(id, 1, session.Id, "FA2026", "Workshop",
                    Instant.AddHours(-2), Instant.AddHours(-1), activity.Version, session.Version, "CLOSED", false,
                    new ContributionAttributes("T1", "Participant", "Club", "None", []),
                    new ExperiencePolicyReference(Guid.NewGuid(), "V1", "FA2026", null, null, "APPROVED", "PROJECT", 2, "REVERSE"));
                var eventId = Guid.NewGuid();
                ids.Add(userId, eventId);
                db.AddOutboxMessage(new AttendanceVerifiedEvent(eventId, Instant.AddHours(-1), userId, attendance.Id, "ROTATING_QR", null, source),
                    ExperienceRoutingKeys.AttendanceVerified);
            }
            await db.SaveChangesAsync();
            Assert.Equal(4, await db.OutboxMessages.CountAsync(x => x.Status == "AwaitingClosingReport"));
        });
        var path = $"/api/activities/{id}/closing-report";
        var submitted = await Send(manager, HttpMethod.Post, path, new { summary = "Completed" }, "xp-report");
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var version = (await Json(submitted)).GetProperty("version").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"{path}/approve",
            new { expectedVersion = version }, "approve-xp-report")).StatusCode);
        await f.WithDb(async db =>
        {
            var rows = await db.OutboxMessages.Where(x => x.EventType == ExperienceRoutingKeys.AttendanceVerified).ToDictionaryAsync(x => x.Id);
            if (withoutXp)
            {
                Assert.Equal(ids.Count, rows.Count);
                Assert.All(rows.Values, row => Assert.Equal("ClosingReportIneligible", row.Status));
                return;
            }
            Assert.Equal(OutboxMessageStatus.Pending, rows[ids[100]].Status);
            Assert.Equal("PARTICIPANT", JsonDocument.Parse(rows[ids[100]].Payload).RootElement.GetProperty("closingReportReviewRole").GetString());
            Assert.Equal(OutboxMessageStatus.Pending, rows[ids[101]].Status);
            Assert.Equal(OutboxMessageStatus.Pending, rows[ids[102]].Status);
            Assert.Equal("HOST", JsonDocument.Parse(rows[ids[102]].Payload).RootElement.GetProperty("closingReportReviewRole").GetString());
            Assert.Equal("ClosingReportIneligible", rows[ids[103]].Status);
        });
    }

    [Theory]
    [InlineData("ACCEPTED", 1)]
    [InlineData("REJECTED", 0)]
    public async Task CampusHandoverTransfersOwnershipOnlyOnAcceptance(string decision, int ownerClub)
    {
        await using var f = await Fixture.Create();
        using var reviewer = f.Client(202);
        using var manager = f.Client(200);
        using var outsider = f.Client(203);
        const string campus = "/api/activities/campus";
        var draft = await CreateCampusDraft(reviewer);
        var id = draft.GetProperty("id").GetInt32();
        var version = draft.GetProperty("version").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(outsider, HttpMethod.Post, $"{campus}/{id}/handover",
            new { expectedVersion = version, clubId = 1 }, "cross-campus-offer")).StatusCode);
        var offered = await Send(reviewer, HttpMethod.Post, $"{campus}/{id}/handover",
            new { expectedVersion = version, clubId = 1 }, "offer-campus-activity");
        Assert.Equal(HttpStatusCode.OK, offered.StatusCode);
        var pending = await Json(offered);
        Assert.Equal(0, pending.GetProperty("clubId").GetInt32());
        var decided = await Send(manager, HttpMethod.Post, $"/api/activities/handover/club/1/{id}/decision",
            new { expectedVersion = pending.GetProperty("handover").GetProperty("version").GetGuid(), decision }, "decide-campus-offer");
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        Assert.Equal(ownerClub, (await Json(decided)).GetProperty("clubId").GetInt32());
    }

    [Fact]
    public async Task CampusDutyEditingKeepsOneHostAndAllowsZeroStaff()
    {
        await using var f = await Fixture.Create();
        using var reviewer = f.Client(202);
        var draft = await CreateCampusDraft(reviewer);
        var path = $"/api/activities/campus/{draft.GetProperty("id").GetInt32()}/duties";
        var staff = new { userId = 100, role = "STAFF", responsibility = "Support" };
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Post, path, staff, "staff-before-host")).StatusCode);

        var original = await Json(await Send(reviewer, HttpMethod.Post, path,
            new { userId = 100, role = "HOST", responsibility = "Lead" }, "first-host"));
        var hostPath = $"{path}/{original.GetProperty("id").GetGuid()}";
        var originalVersion = original.GetProperty("version").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Post, $"{hostPath}/remove",
            new { expectedVersion = originalVersion }, "remove-last-host")).StatusCode);
        var changed = await Send(reviewer, HttpMethod.Patch, hostPath,
            new { userId = 101, role = "HOST", responsibility = "Lead", expectedVersion = originalVersion }, "change-host");
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Patch, hostPath,
            new { userId = 100, role = "HOST", responsibility = "Lead", expectedVersion = originalVersion }, "stale-host")).StatusCode);

        var noStaff = await Json(await Send(reviewer, HttpMethod.Put, $"{path}/staff-capacity",
            new { staffCapacity = 0, expectedVersion = draft.GetProperty("version").GetGuid() }, "zero-staff"));
        Assert.Equal(0, noStaff.GetProperty("staffCapacity").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Post, path, staff, "capacity-full")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Put, $"{path}/staff-capacity",
            new { staffCapacity = 2, expectedVersion = noStaff.GetProperty("version").GetGuid() }, "more-staff-slots")).StatusCode);
        var added = await Json(await Send(reviewer, HttpMethod.Post, path, staff, "add-staff"));
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"{path}/{added.GetProperty("id").GetGuid()}/remove",
            new { expectedVersion = added.GetProperty("version").GetGuid() }, "remove-staff")).StatusCode);
        await f.WithDb(async db =>
        {
            var host = await db.Set<CampusActivityDuty>().SingleAsync();
            Assert.Equal(101, host.UserId);
            Assert.Equal("HOST", host.Role);
        });
    }

    [Fact]
    public async Task CampusFinalizationClosesRecapAndIssuesAllCertificatesForTheConfirmedRole()
    {
        await using var f = await Fixture.Create();
        using var reviewer = f.Client(202);
        using var student = f.Client(100);
        using var otherStudent = f.Client(101);
        var draft = await CreateCampusDraft(reviewer);
        var id = draft.GetProperty("id").GetInt32();
        var path = $"/api/activities/campus/{id}";
        var start = Instant.AddDays(3);
        var configured = await Send(reviewer, HttpMethod.Put, $"{path}/xp-policy", new
        {
            expectedVersion = draft.GetProperty("version").GetGuid(),
            policyVersion = CampusPolicyVersion,
            tier = "T2",
            pillarWeights = new[] { new { pillar = "Academic", weight = 1 } }
        }, "configure-campus-xp");
        Assert.Equal(HttpStatusCode.OK, configured.StatusCode);
        var assignment = await Send(reviewer, HttpMethod.Post, $"{path}/duties",
            new { userId = 101, role = "HOST", responsibility = "Host the workshop" }, "campus-host");
        Assert.Equal(HttpStatusCode.OK, assignment.StatusCode);
        var duty = await Json(assignment);
        var session = await Send(reviewer, HttpMethod.Post, $"{path}/sessions", new
        {
            expectedVersion = (await Json(configured)).GetProperty("version").GetGuid(),
            location = "Hall",
            startTimeUtc = start,
            endTimeUtc = start.AddHours(1),
            opensAt = start,
            closesAt = start.AddHours(1)
        }, "campus-session");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        var savedSession = await Json(session);
        var sessionId = savedSession.GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"{path}/publish", new
        {
            expectedVersion = savedSession.GetProperty("activityVersion").GetGuid(),
            registrationOpensAt = Instant.AddHours(1),
            registrationClosesAt = start
        }, "publish-campus-activity")).StatusCode);
        f.Clock.Utc = Instant.AddHours(2);
        Assert.Equal(HttpStatusCode.OK, (await Send(student, HttpMethod.Post, $"/api/activities/{id}/participants",
            new { }, "register-campus")).StatusCode);
        var attendancePath = $"{path}/sessions/{sessionId}/attendance";
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Post, attendancePath,
            new { userId = 100 }, "early-campus-attendance")).StatusCode);
        f.Clock.Utc = start;
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, attendancePath,
            new { userId = 100 }, "verify-campus-attendance")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post,
            $"{path}/duties/{duty.GetProperty("id").GetGuid()}/confirm",
            new { expectedVersion = duty.GetProperty("version").GetGuid() }, "confirm-campus-host")).StatusCode);
        await f.WithDb(async db => Assert.Single(await db.OutboxMessages.Where(x => x.Status == "AwaitingClosingReport").ToListAsync()));
        var certificates = $"/api/activities/{id}/certificate-definitions";
        for (var i = 1; i <= 2; i++)
            Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, certificates,
                new { role = "PARTICIPANT", title = $"Certificate {i}", badgePng = TransparentPng, framePng = TransparentPng }, $"define-{i}")).StatusCode);
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.SingleAsync();
            activity.Status = ActivityStatuses.Completed;
            activity.UpdatedAtUtc = start.AddHours(2);
            await db.SaveChangesAsync();
        });
        f.Clock.Utc = start.AddHours(2);
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Put, $"/api/activities/{id}/final-roles/100",
            new { role = "PARTICIPANT" }, "campus-final-role")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Put, $"/api/activities/{id}/final-roles/101",
            new { role = "HOST" }, "campus-host-final-role")).StatusCode);
        var recap = $"/api/activities/{id}/recap";
        Assert.Equal(HttpStatusCode.Forbidden, (await student.GetAsync(recap)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reviewer.GetAsync(recap)).StatusCode);
        var reportPath = $"/api/activities/campus/{id}/report";
        var created = await Send(reviewer, HttpMethod.Post, reportPath, new { summary = "Campus activity completed" }, "campus-report");
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var report = await Json(created);
        Assert.Empty((await student.GetFromJsonAsync<JsonElement>("/api/activities/certificates/me")).GetProperty("items").EnumerateArray());
        var version = report.GetProperty("version").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"{reportPath}/finalize", new { expectedVersion = version }, "finalize-campus-report")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Post, $"{reportPath}/finalize", new { expectedVersion = version }, "finalize-again")).StatusCode);
        Guid activityVersion = default, sessionVersion = default;
        await f.WithDb(async db =>
        {
            activityVersion = (await db.Activities.SingleAsync()).Version;
            sessionVersion = (await db.Sessions.SingleAsync()).Version;
        });
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Delete, $"/api/activities/{id}",
            new { expectedVersion = activityVersion, reason = "Try to cancel finalized activity" }, "cancel-finalized-activity")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Post, $"/api/activities/{id}/sessions/{sessionId}/cancel",
            new { expectedVersion = sessionVersion, reason = "Try to cancel finalized session" }, "cancel-finalized-session")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.GetAsync(recap)).StatusCode);
        await f.WithDb(async db =>
        {
            var attendanceXp = await db.OutboxMessages.SingleAsync(x => x.EventType == ExperienceRoutingKeys.AttendanceVerified);
            Assert.Equal(OutboxMessageStatus.Pending, attendanceXp.Status);
            var dutyXp = await db.OutboxMessages.SingleAsync(x => x.EventType == ExperienceRoutingKeys.ClosingDutyXp);
            Assert.Equal(101, JsonDocument.Parse(dutyXp.Payload).RootElement.GetProperty("userId").GetInt32());
        });
        var issued = (await student.GetFromJsonAsync<JsonElement>("/api/activities/certificates/me")).GetProperty("items");
        Assert.Equal(2, issued.GetArrayLength());
        var certificateId = issued[0].GetProperty("id").GetGuid();
        const string displayPath = "/api/activities/certificates/me/display";
        var selection = new { expectedVersion = Guid.Empty, badgeId = certificateId, frameId = certificateId, badgeX = 50, badgeY = 50, badgeSize = 15 };
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(otherStudent, HttpMethod.Put, displayPath, selection, "equip-unowned")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(student, HttpMethod.Put, displayPath, selection, "equip-owned")).StatusCode);
        Assert.Equal(TransparentPng, (await student.GetFromJsonAsync<JsonElement>(displayPath)).GetProperty("framePng").GetString());
        Assert.Empty((await otherStudent.GetFromJsonAsync<JsonElement>("/api/activities/certificates/me")).GetProperty("items").EnumerateArray());
    }

    [Theory]
    [InlineData("/api/activities/certificates/me")]
    [InlineData("/api/activities/certificates/club/1")]
    public async Task CertificatePagesKeepEveryDefinitionForAnActivityTogetherAndScopeBeforePaging(string path)
    {
        await using var f = await Fixture.Create();
        await f.WithDb(async db =>
        {
            foreach (var (activityId, count) in new[] { (10, 2), (20, 13), (30, 1) })
            {
                db.Activities.Add(new ClubActivity
                {
                    Id = activityId,
                    ClubId = 1,
                    ClubName = "Club One",
                    Title = $"Activity {activityId}",
                    StartTimeUtc = Instant.AddDays(-2),
                    EndTimeUtc = Instant.AddDays(-1),
                    CreatedByUserId = 200
                });
                for (var index = 0; index < count; index++)
                {
                    var definition = new ActivityCertificateDefinition
                    {
                        Id = Guid.NewGuid(),
                        ActivityId = activityId,
                        Role = "PARTICIPANT",
                        Title = $"Certificate {index}",
                        BadgePng = TransparentPng,
                        CreatedAtUtc = Instant
                    };
                    db.Add(definition);
                    foreach (var kind in new[] { "STUDENT", "CLUB" })
                        db.Add(new ActivityCertificate
                        {
                            Id = Guid.NewGuid(),
                            ActivityId = activityId,
                            DefinitionId = definition.Id,
                            RecipientKind = kind,
                            RecipientId = activityId == 30 ? (kind == "STUDENT" ? 101 : 2) : (kind == "STUDENT" ? 100 : 1),
                            RecipientName = "Recipient",
                            ActivityTitle = $"Activity {activityId}",
                            IssuerName = "Club One",
                            IssuedAtUtc = Instant
                        });
                }
            }
            await db.SaveChangesAsync();
        });
        using var client = f.Client(100);
        var first = await client.GetFromJsonAsync<JsonElement>(path + "?page=1");
        var firstRows = first.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(13, firstRows.Length);
        Assert.All(firstRows, row => Assert.Equal(20, row.GetProperty("activityId").GetInt32()));
        Assert.True(first.GetProperty("hasMore").GetBoolean());
        var second = await client.GetFromJsonAsync<JsonElement>(path + "?page=2");
        var secondRows = second.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, secondRows.Length);
        Assert.All(secondRows, row => Assert.Equal(10, row.GetProperty("activityId").GetInt32()));
        Assert.False(second.GetProperty("hasMore").GetBoolean());
        Assert.Empty(firstRows.Select(row => row.GetProperty("id").GetGuid()).Intersect(secondRows.Select(row => row.GetProperty("id").GetGuid())));
        var empty = await client.GetFromJsonAsync<JsonElement>(path + "?page=3");
        Assert.Empty(empty.GetProperty("items").EnumerateArray());
        Assert.False(empty.GetProperty("hasMore").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(path + "?page=0")).StatusCode);
        using var other = f.Client(101);
        var own = await other.GetFromJsonAsync<JsonElement>("/api/activities/certificates/me");
        Assert.Equal(30, Assert.Single(own.GetProperty("items").EnumerateArray()).GetProperty("activityId").GetInt32());
    }

    private static async Task<JsonElement> CreateCampusDraft(HttpClient reviewer)
    {
        var created = await Send(reviewer, HttpMethod.Post, "/api/activities/campus", new
        {
            title = "Campus workshop",
            description = "Workshop for students",
            location = "Hall",
            semesterId = "FA2026",
            startTimeUtc = Instant.AddDays(3),
            endTimeUtc = Instant.AddDays(3).AddHours(2)
        }, "campus-draft");
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        return await Json(created);
    }

    [Fact]
    public async Task CampusContestCanBeEnabledByItsReviewerBeforePublication()
    {
        await using var f = await Fixture.Create();
        using var reviewer = f.Client(202);
        using var outsider = f.Client(203);
        var draft = await CreateCampusDraft(reviewer);
        var id = draft.GetProperty("id").GetInt32();
        var path = $"/api/activities/{id}/contest";
        var inactive = await reviewer.GetFromJsonAsync<JsonElement>(path);
        Assert.False(inactive.GetProperty("enabled").GetBoolean());
        Assert.True(inactive.GetProperty("canConfigure").GetBoolean());
        Assert.True(inactive.GetProperty("canSetContestType").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(path)).StatusCode);

        ContestConfigurationInput Plan(Guid version, bool enabled, bool requiresAttendance, decimal attendancePoints = 0) =>
            new(version, enabled, attendancePoints, 0, 100, [], requiresAttendance, "https://example.com/bai-thi");
        var onlinePlan = Plan(Guid.Empty, true, false);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(reviewer, HttpMethod.Put, path,
            onlinePlan with { AttendancePoints = 1 }, "online-attendance-points")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Put, path, onlinePlan, "online-contest")).StatusCode);
        var online = await reviewer.GetFromJsonAsync<JsonElement>(path);
        Assert.True(online.GetProperty("enabled").GetBoolean());
        Assert.False(online.GetProperty("requiresAttendance").GetBoolean());
        Assert.Equal(0m, online.GetProperty("attendancePoints").GetDecimal());
        Assert.True(online.GetProperty("hasSubmissionLink").GetBoolean());
        var campus = $"/api/activities/campus/{id}";
        var operations = await reviewer.GetFromJsonAsync<JsonElement>($"{campus}/operations");
        Assert.False(operations.GetProperty("attendanceRequired").GetBoolean());
        var session = await Send(reviewer, HttpMethod.Post, $"{campus}/sessions", new
        {
            expectedVersion = draft.GetProperty("version").GetGuid(), location = "Hall", startTimeUtc = Instant.AddDays(3),
            endTimeUtc = Instant.AddDays(3).AddHours(1), opensAt = Instant.AddDays(3), closesAt = Instant.AddDays(3).AddHours(1)
        }, "online-qr-session");
        Assert.Equal(HttpStatusCode.Conflict, session.StatusCode);
        Assert.Equal("CONTEST_ATTENDANCE_NOT_REQUIRED", (await Json(session)).GetProperty("code").GetString());

        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Put, path,
            Plan(online.GetProperty("version").GetGuid(), true, true), "offline-contest")).StatusCode);
        var offline = await reviewer.GetFromJsonAsync<JsonElement>(path);
        Assert.True(offline.GetProperty("requiresAttendance").GetBoolean());
        Assert.Equal(0m, offline.GetProperty("attendancePoints").GetDecimal());
        Assert.True((await reviewer.GetFromJsonAsync<JsonElement>($"{campus}/operations")).GetProperty("attendanceRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"{campus}/publish", new
        {
            expectedVersion = draft.GetProperty("version").GetGuid(),
            registrationOpensAt = Instant.AddHours(1), registrationClosesAt = Instant.AddDays(3)
        }, "publish-contest")).StatusCode);
        var published = await reviewer.GetFromJsonAsync<JsonElement>(path);
        Assert.False(published.GetProperty("canSetContestType").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Put, path,
            Plan(published.GetProperty("version").GetGuid(), false, true), "disable-published-contest")).StatusCode);
    }

    [Fact]
    public async Task CampusRecruitmentCanBePostedAfterCreationAndApprovedIntoEditableDuties()
    {
        await using var f = await Fixture.Create(bookingDates: true);
        using var reviewer = f.Client(202);
        using var outsideCampus = f.Client(203);
        using var student = f.Client(100);
        using var otherStudent = f.Client(101);
        var draft = await CreateCampusDraft(reviewer);
        var id = draft.GetProperty("id").GetInt32();
        var campus = $"/api/activities/campus/{id}";
        var path = $"{campus}/recruitment";
        var positionId = Guid.NewGuid();
        object Plan(Guid version, string status) => new
        {
            expectedVersion = version, title = "Đón khách hội thảo", description = "Hướng dẫn diễn giả và sinh viên vào hội trường.", status,
            positions = new[] { new { id = positionId, title = "Điều phối hội trường", role = "HOST", responsibility = "Đón diễn giả", capacity = 1 } }
        };
        Assert.Equal(HttpStatusCode.Forbidden, (await student.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Put, path, Plan(Guid.Empty, "OPEN"), "early-recruitment")).StatusCode);
        var recruitment = await Send(reviewer, HttpMethod.Put, path, Plan(Guid.Empty, "DRAFT"), "draft-recruitment");
        Assert.Equal(HttpStatusCode.OK, recruitment.StatusCode);
        var postVersion = (await Json(recruitment)).GetProperty("version").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"{campus}/publish", new
        {
            expectedVersion = draft.GetProperty("version").GetGuid(),
            registrationOpensAt = Instant.AddHours(1), registrationClosesAt = Instant.AddDays(3)
        }, "publish-campus-recruitment")).StatusCode);
        Assert.Empty((await student.GetFromJsonAsync<JsonElement>(path)).GetProperty("positions").EnumerateArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(outsideCampus, HttpMethod.Put, path, Plan(postVersion, "OPEN"), "other-campus-recruitment")).StatusCode);
        var published = await Send(reviewer, HttpMethod.Put, path, Plan(postVersion, "OPEN"), "publish-recruitment");
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        postVersion = (await Json(published)).GetProperty("version").GetGuid();
        var directory = await student.GetFromJsonAsync<JsonElement>("/api/activities/recruitment-directory");
        Assert.Contains(directory.GetProperty("items").EnumerateArray(), x => x.GetProperty("id").GetInt32() == id);

        var join = $"{path}/positions/{positionId}/join";
        var applied = await Send(student, HttpMethod.Post, join, new { }, "apply-campus-host");
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(student, HttpMethod.Post, join, new { }, "apply-campus-host-again")).StatusCode);
        Assert.Empty((await otherStudent.GetFromJsonAsync<JsonElement>(path)).GetProperty("applications").EnumerateArray());
        var close = await Send(reviewer, HttpMethod.Put, path, Plan(postVersion, "CLOSED"), "close-recruitment");
        Assert.Equal(HttpStatusCode.OK, close.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(otherStudent, HttpMethod.Post, join, new { }, "apply-closed-recruitment")).StatusCode);
        var post = await reviewer.GetFromJsonAsync<JsonElement>(path);
        var application = Assert.Single(post.GetProperty("applications").EnumerateArray());
        var decision = $"{path}/applications/{application.GetProperty("id").GetGuid()}/review";
        var review = new { expectedVersion = application.GetProperty("version").GetGuid(), approve = true, note = "Hẹn gặp tại hội trường" };
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(student, HttpMethod.Post, decision, review, "self-review")).StatusCode);
        var approved = await Send(reviewer, HttpMethod.Post, decision, review, "approve-campus-host");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var studentView = await student.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("APPROVED", studentView.GetProperty("applications")[0].GetProperty("status").GetString());
        Assert.Equal("HOST", studentView.GetProperty("duties")[0].GetProperty("role").GetString());

        var operation = await reviewer.GetFromJsonAsync<JsonElement>($"{campus}/operations");
        var duty = Assert.Single(operation.GetProperty("duties").EnumerateArray());
        var edit = $"{campus}/duties/{duty.GetProperty("id").GetGuid()}";
        var edited = await Send(reviewer, HttpMethod.Patch, edit, new
        {
            expectedVersion = duty.GetProperty("version").GetGuid(), userId = 100, role = "HOST", responsibility = "Đón khách tại cổng chính"
        }, "edit-recruited-host");
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        studentView = await student.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("Đón khách tại cổng chính", studentView.GetProperty("duties")[0].GetProperty("responsibility").GetString());
        Assert.Equal(1, studentView.GetProperty("positions")[0].GetProperty("filled").GetInt32());
    }

    [Fact]
    public async Task CampusDraftRegistrationWindowIsSavedWithoutPublishingAndSurvivesPlanEdits()
    {
        await using var f = await Fixture.Create();
        using var reviewer = f.Client(202);
        var draft = await CreateCampusDraft(reviewer);
        var id = draft.GetProperty("id").GetInt32();
        var path = $"/api/activities/campus/{id}";
        var start = Instant.AddDays(3);
        var opensAt = Instant.AddHours(1);
        JsonObject Plan(Guid version) => new()
        {
            ["title"] = "Campus workshop",
            ["description"] = "clubhub-rich-text:v1\n[{\"tag\":\"p\",\"children\":[{\"tag\":\"strong\",\"children\":[\"Workshop\"]}]}]",
            ["location"] = "Hall",
            ["semesterId"] = "FA2026",
            ["startTimeUtc"] = start,
            ["endTimeUtc"] = start.AddHours(2),
            ["expectedVersion"] = version
        };
        var plan = Plan(draft.GetProperty("version").GetGuid());
        plan["registrationWindow"] = new JsonObject { ["opensAt"] = opensAt, ["closesAt"] = start.AddMinutes(1) };
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(reviewer, HttpMethod.Put, path, plan, "invalid-draft-window")).StatusCode);

        plan["registrationWindow"] = new JsonObject { ["opensAt"] = opensAt, ["closesAt"] = start };
        var saved = await Send(reviewer, HttpMethod.Put, path, plan, "save-draft-window");
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var view = await Json(saved);
        Assert.Equal("DRAFT", view.GetProperty("publicationStatus").GetString());
        Assert.Equal(opensAt, view.GetProperty("registrationOpensAt").GetDateTimeOffset());
        Assert.Equal(start, view.GetProperty("registrationClosesAt").GetDateTimeOffset());
        Assert.Equal(plan["description"]!.GetValue<string>(), view.GetProperty("description").GetString());

        var read = await reviewer.GetFromJsonAsync<JsonElement>("/api/activities/campus");
        Assert.Equal(opensAt, Assert.Single(read.EnumerateArray()).GetProperty("registrationOpensAt").GetDateTimeOffset());
        var updated = await Send(reviewer, HttpMethod.Put, path,
            Plan(view.GetProperty("version").GetGuid()), "update-draft-without-window");
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var updatedView = await Json(updated);
        Assert.Equal(opensAt, updatedView.GetProperty("registrationOpensAt").GetDateTimeOffset());

        var clear = Plan(updatedView.GetProperty("version").GetGuid());
        clear["registrationWindow"] = new JsonObject { ["opensAt"] = null, ["closesAt"] = null };
        var cleared = await Send(reviewer, HttpMethod.Put, path, clear, "clear-draft-window");
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await Json(cleared)).GetProperty("registrationOpensAt").ValueKind);
    }

    [Fact]
    public async Task CampusDraftStaysPrivateWhenPublicationIsScheduledAndCanBeCancelled()
    {
        await using var f = await Fixture.Create();
        using var reviewer = f.Client(202);
        var draft = await CreateCampusDraft(reviewer);
        var id = draft.GetProperty("id").GetInt32();
        var path = $"/api/activities/campus/{id}";
        var publishAt = Instant.AddHours(1);
        var scheduled = await Send(reviewer, HttpMethod.Post, $"{path}/publish", new
        {
            expectedVersion = draft.GetProperty("version").GetGuid(),
            publishAtUtc = publishAt,
            registrationOpensAt = publishAt.AddHours(1),
            registrationClosesAt = Instant.AddDays(3)
        }, "schedule-campus");
        Assert.Equal(HttpStatusCode.OK, scheduled.StatusCode);
        var view = await Json(scheduled);
        Assert.Equal("DRAFT", view.GetProperty("publicationStatus").GetString());
        Assert.Equal(publishAt, view.GetProperty("publishAtUtc").GetDateTimeOffset());
        var cancelled = await Send(reviewer, HttpMethod.Post, $"{path}/cancel-publication",
            new { expectedVersion = view.GetProperty("version").GetGuid() }, "cancel-campus");
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await Json(cancelled)).GetProperty("publishAtUtc").ValueKind);
    }

    [Fact]
    public async Task CampusDutyMakesHostEligibleOnlyAfterIndependentConfirmation()
    {
        await using var f = await Fixture.Create();
        using var reviewer = f.Client(202);
        using var outsider = f.Client(203);
        var draft = await CreateCampusDraft(reviewer);
        var id = draft.GetProperty("id").GetInt32();
        var path = $"/api/activities/campus/{id}";
        var assigned = await Send(reviewer, HttpMethod.Post, $"{path}/duties",
            new { userId = 100, role = "HOST", responsibility = "Introduce speakers" }, "assign-campus-host");
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        var duty = await Json(assigned);
        var confirm = $"{path}/duties/{duty.GetProperty("id").GetGuid()}/confirm";
        var input = new { expectedVersion = duty.GetProperty("version").GetGuid() };
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(outsider, HttpMethod.Post, confirm, input, "foreign-campus-confirm")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Post, confirm, input, "early-duty-confirm")).StatusCode);
        var published = await Send(reviewer, HttpMethod.Post, $"{path}/publish", new
        {
            expectedVersion = draft.GetProperty("version").GetGuid(),
            registrationOpensAt = Instant.AddHours(1),
            registrationClosesAt = Instant.AddDays(3)
        }, "publish-campus-duty");
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        f.Clock.Utc = Instant.AddDays(3).AddHours(2);
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.SingleAsync();
            activity.Status = ActivityStatuses.Completed;
            activity.PublicationStatus = "COMPLETED";
            activity.UpdatedAtUtc = f.Clock.Utc;
            await db.SaveChangesAsync();
        });
        var roles = $"/api/activities/{id}/final-roles";
        var before = await reviewer.GetFromJsonAsync<JsonElement>(roles);
        Assert.Empty(before.GetProperty("items")[0].GetProperty("eligibleRoles").EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, confirm, input, "confirm-campus-host")).StatusCode);
        var after = await reviewer.GetFromJsonAsync<JsonElement>(roles);
        Assert.Equal("HOST", after.GetProperty("items")[0].GetProperty("eligibleRoles")[0].GetString());
    }

    [Fact]
    public async Task ApplicationTypeGeneratesTagsAndLocksTheScoringPillar()
    {
        await using var f = await Fixture.Create(clubCampus: CampusCodes.Hanoi);
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        const string applications = "/api/activity-applications";
        foreach (var invalid in new[] { null, ExperienceCategories.RealWorldWork, "workshop" })
        {
            var rejected = await Send(manager, HttpMethod.Post, applications, Payload(activityType: invalid), "invalid-" + invalid);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        var created = await Send(manager, HttpMethod.Post, applications,
            Payload(activityType: ExperienceCategories.Research, tagSelection: new(["Community"], "workshop", ["Robot"])), "typed");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var app = await Json(created);
        Assert.Equal(ExperienceCategories.Research, app.GetProperty("activityType").GetString());
        var path = $"{applications}/{app.GetProperty("id").GetInt32()}";
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"{path}/submit", new { expectedVersion = 1 }, "submit")).StatusCode);
        var approved = await Send(reviewer, HttpMethod.Post, $"{path}/review",
            new { expectedVersion = 2, decision = "APPROVED" }, "approve");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var id = (await Json(approved)).GetProperty("activityId").GetInt32();
        var activityPath = $"/api/activities/{id}";
        var activityResponse = await reviewer.GetAsync(activityPath);
        Assert.Equal(HttpStatusCode.OK, activityResponse.StatusCode);
        var activity = await Json(activityResponse);
        Assert.Equal(new[] { "Nghiên cứu", "Club One", "Robot" },
            activity.GetProperty("discoveryTags").EnumerateArray().Select(x => x.GetProperty("label").GetString()));
        var updated = await Send(reviewer, HttpMethod.Put, $"{activityPath}/discovery-tags", new
        {
            expectedVersion = activity.GetProperty("version").GetGuid(),
            tagSelection = new DiscoveryTagSelection(["Global"], "competition", ["IoT"]) { ActivityType = "Global" }
        }, "update-tags");
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var config = await Send(reviewer, HttpMethod.Put, $"/api/activities/campus/{id}/xp-policy", new
        {
            expectedVersion = (await Json(updated)).GetProperty("version").GetGuid(),
            policyVersion = CampusPolicyVersion,
            tier = "T3",
            pillarWeights = new[] { new PillarWeight("Academic", 1m) }
        }, "configure");
        Assert.Equal(HttpStatusCode.OK, config.StatusCode);
        await f.WithDb(async db =>
        {
            var row = await db.Activities.SingleAsync();
            var source = JsonSerializer.Deserialize<ExperienceSourceSnapshot>(row.ScoringSnapshotJson!,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(new PillarWeight(ExperienceCategories.Research, 1m), Assert.Single(source.Attributes.PillarWeights));
            Assert.Equal(13m, Assert.Single(VerifiedExperienceRules.Allocate(13m, source.Attributes.PillarWeights)).Value);
            Assert.Equal(new[] { "Nghiên cứu", "Club One", "IoT" }, DiscoveryTags.ForActivity(
                row.TagSelectionJson, source.Attributes.PillarWeights, row.ClubId, row.ClubName).Select(x => x.Label));
        });
    }

    [Fact]
    public async Task ApplicationRoomsFollowTheApprovedPlanIntoTheMatchingOnsiteSession()
    {
        await using var f = await Fixture.Create(clubCampus: CampusCodes.Hanoi, bookingDates: true);
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        var rooms = new[]
        {
            new CampusVenue { CampusCode = CampusCodes.Hanoi, Code = "A", Name = "Hội trường A" },
            new CampusVenue { CampusCode = CampusCodes.Hanoi, Code = "B", Name = "Hội trường B" },
            new CampusVenue { CampusCode = CampusCodes.HoChiMinh, Code = "A", Name = "Khác campus" }
        };
        await f.WithDb(async db => { db.AddRange(rooms); await db.SaveChangesAsync(); });
        var catalog = await Json(await manager.GetAsync("/api/activity-applications/venue-catalog?clubId=1"));
        Assert.Equal(rooms.Take(2).Select(x => x.Id), catalog.GetProperty("venues").EnumerateArray().Select(x => x.GetProperty("id").GetInt32()));
        const string applications = "/api/activity-applications";
        var ids = rooms.Take(2).Select(x => x.Id).ToArray();
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(manager, HttpMethod.Post, applications,
            Payload(venueIds: [rooms[2].Id]), "other-campus")).StatusCode);
        var created = await Send(manager, HttpMethod.Post, applications, Payload(venueIds: ids), "rooms-draft");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var path = $"{applications}/{(await Json(created)).GetProperty("id").GetInt32()}";
        var reopened = await Json(await manager.GetAsync(path));
        Assert.Equal(ids, reopened.GetProperty("venueIds").EnumerateArray().Select(x => x.GetInt32()));
        var submitted = await Send(manager, HttpMethod.Post, $"{path}/submit", new { expectedVersion = 1 }, "rooms-submit");
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var submittedPlan = await Json(submitted);
        var savedPoint = submittedPlan.GetProperty("venueLocation").GetProperty("mapPoint");
        const string queuePath = "/api/activity-bookings/campuses/HAN/queue?weekOf=2026-10-19";
        var request = Assert.Single((await Json(await reviewer.GetAsync(queuePath))).EnumerateArray());
        var requestId = request.GetProperty("id").GetInt32();
        Assert.Equal(requestId, submittedPlan.GetProperty("booking").GetProperty("request").GetProperty("id").GetInt32());
        Assert.Equal("PENDING", request.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, request.GetProperty("sessionId").ValueKind);
        Assert.Equal(ids, request.GetProperty("requestedVenueIds").EnumerateArray().Select(x => x.GetInt32()));
        var decision = await Send(reviewer, HttpMethod.Put, $"/api/activity-bookings/{requestId}/decision",
            new { version = request.GetProperty("version").GetGuid(), venueIds = ids }, "confirm-before-approval");
        Assert.Equal(HttpStatusCode.OK, decision.StatusCode);
        var reviewedBooking = (await Json(await manager.GetAsync(path))).GetProperty("booking");
        Assert.Equal("CONFIRMED", reviewedBooking.GetProperty("request").GetProperty("venueStatus").GetString());
        Assert.Equal(new[] { "Hội trường A", "Hội trường B" }, reviewedBooking.GetProperty("confirmedVenues").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(21.0124167, savedPoint.GetProperty("latitude").GetDouble());
        Assert.Equal(105.5252892, savedPoint.GetProperty("longitude").GetDouble());
        await f.WithDb(async db =>
        {
            db.Add(new CampusBookingLayout
            {
                CampusCode = CampusCodes.Hanoi, Building = "", Floor = "",
                AttendanceLatitude = 21.1, AttendanceLongitude = 105.6
            });
            await db.SaveChangesAsync();
        });
        var approved = await Send(reviewer, HttpMethod.Post, $"{path}/review",
            new { expectedVersion = 2, decision = "APPROVED" }, "rooms-approve");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var approvedPlan = await Json(approved);
        Assert.Equal("Hội trường A · Hội trường B", approvedPlan.GetProperty("location").GetString());
        var activityId = approvedPlan.GetProperty("activityId").GetInt32();
        var start = Instant.AddDays(1);
        var end = Instant.AddDays(3);
        Guid version = default;
        await f.WithDb(async db =>
        {
            var pendingSession = await db.Set<ActivityBooking>().SingleAsync();
            Assert.Null(pendingSession.SessionId);
            Assert.Equal(activityId, pendingSession.ActivityId);
            var activity = await db.Activities.SingleAsync();
            version = activity.Version;
            activity.PublicationStatus = "PUBLISHED";
            var source = new ExperienceSourceSnapshot(activityId, 1, 0, "FA2026", activity.Title,
                start, end, version, Guid.Empty, "PUBLISHED", false,
                new ContributionAttributes("T3", "Participant", "Club", "None", [new PillarWeight("Academic", 1m)]),
                new ExperiencePolicyReference(CampusPolicyVersion, "V1", "FA2026", null, null, "APPROVED", "PROJECT", 2, "REVERSE"));
            activity.ScoringSnapshotJson = JsonSerializer.Serialize(source, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await db.SaveChangesAsync();
        });
        var schedule = $"/api/activities/{activityId}/sessions";
        var onsite = new AttendancePolicyRequest("ONSITE", start, start.AddHours(1), new(10, 106, 100), true);
        var differentWindow = new CreateActivitySessionsRequest(version, onsite, start, end.AddHours(-1));
        var different = await Send(manager, HttpMethod.Post, schedule, differentWindow, "other-window");
        Assert.Equal(HttpStatusCode.OK, different.StatusCode);
        version = (await Json(different)).GetProperty("activityVersion").GetGuid();
        var exactWindow = new CreateActivitySessionsRequest(version, onsite, start, end);
        var matching = await Send(manager, HttpMethod.Post, schedule, exactWindow, "matching-window");
        Assert.Equal(HttpStatusCode.OK, matching.StatusCode);
        var activityVersion = (await Json(matching)).GetProperty("activityVersion").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, schedule, exactWindow, "matching-window")).StatusCode);
        var queue = await Json(await reviewer.GetAsync(queuePath));
        var queued = Assert.Single(queue.EnumerateArray());
        Assert.Equal(requestId, queued.GetProperty("id").GetInt32());
        Assert.Equal("CONFIRMED", queued.GetProperty("status").GetString());
        Assert.Equal(activityId, queued.GetProperty("activityId").GetInt32());
        Assert.Equal(ids, queued.GetProperty("requestedVenueIds").EnumerateArray().Select(x => x.GetInt32()));
        await f.WithDb(async db =>
        {
            var booking = await db.Set<ActivityBooking>().Include(x => x.AdditionalVenues).SingleAsync();
            Assert.Equal("CONFIRMED", booking.Status);
            Assert.Equal(ids[0], booking.RequestedVenueId);
            Assert.Equal(ids[1], Assert.Single(booking.AdditionalVenues, x => !x.IsConfirmed).VenueId);
            Assert.Equal(Instant, booking.RequestedAtUtc);
            Assert.Equal(end, booking.EndsAtUtc);
            var session = await db.Sessions.FindAsync(booking.SessionId);
            Assert.Equal(21.0124167, session!.Latitude);
            Assert.Equal(105.5252892, session.Longitude);
            Assert.Equal(500d, session.RadiusMeters);
        });

        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Delete, $"/api/activities/{activityId}",
            new { expectedVersion = activityVersion, reason = "CLB hủy hoạt động" }, "club-cancel-booked-activity")).StatusCode);
        await f.WithDb(async db => Assert.Equal("CANCELLED", (await db.Set<ActivityBooking>().SingleAsync()).Status));
    }

    public sealed class BookingSqliteModelCustomizer(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            // SQLite has no ordered DateTimeOffset type. Compare UTC ticks in date-ordered queries.
            modelBuilder.Entity<ActivityClosingReport>().Property(x => x.SubmittedAtUtc)
                .HasConversion(x => x.UtcTicks, x => new DateTimeOffset(x, TimeSpan.Zero));
            modelBuilder.Entity<ActivityBooking>().Property(x => x.StartsAtUtc)
                .HasConversion(x => x.UtcTicks, x => new DateTimeOffset(x, TimeSpan.Zero));
            modelBuilder.Entity<ActivityBooking>().Property(x => x.EndsAtUtc)
                .HasConversion(x => x.UtcTicks, x => new DateTimeOffset(x, TimeSpan.Zero));
            modelBuilder.Entity<ClubActivity>().Property(x => x.StartTimeUtc)
                .HasConversion(x => x.UtcTicks, x => new DateTimeOffset(x, TimeSpan.Zero));
            modelBuilder.Entity<ClubActivity>().Property(x => x.EndTimeUtc)
                .HasConversion(x => x.UtcTicks, x => new DateTimeOffset(x, TimeSpan.Zero));
            modelBuilder.Entity<ActivitySession>().Property(x => x.StartTimeUtc)
                .HasConversion(x => x.UtcTicks, x => new DateTimeOffset(x, TimeSpan.Zero));
            modelBuilder.Entity<ActivitySession>().Property(x => x.EndTimeUtc)
                .HasConversion(x => x.UtcTicks, x => new DateTimeOffset(x, TimeSpan.Zero));
            modelBuilder.Entity<ActivitySession>().Property(x => x.ClosesAt)
                .HasConversion(x => x.UtcTicks, x => new DateTimeOffset(x, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task RejectingApplicationCancelsItsBookingAndReleasesConfirmedRoom()
    {
        await using var f = await Fixture.Create(clubCampus: CampusCodes.Hanoi, bookingDates: true);
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        var room = new CampusVenue { CampusCode = CampusCodes.Hanoi, Code = "A", Name = "Hội trường A" };
        await f.WithDb(async db => { db.Add(room); await db.SaveChangesAsync(); });
        const string applications = "/api/activity-applications";
        const string queue = "/api/activity-bookings/campuses/HAN/queue?weekOf=2026-10-19";
        var created = await Json(await Send(manager, HttpMethod.Post, applications, Payload(venueIds: [room.Id]), "reject-booking-draft"));
        var path = $"{applications}/{created.GetProperty("id").GetInt32()}";
        Assert.Empty((await Json(await reviewer.GetAsync(queue))).EnumerateArray());
        var submit = new { expectedVersion = 1 };
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"{path}/submit", submit, "reject-booking-submit")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"{path}/submit", submit, "reject-booking-submit")).StatusCode);

        var booking = Assert.Single((await Json(await reviewer.GetAsync(queue))).EnumerateArray());
        var bookingId = booking.GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Put, $"/api/activity-bookings/{bookingId}/decision",
            new { version = booking.GetProperty("version").GetGuid(), venueIds = new[] { room.Id } }, "room-before-reject")).StatusCode);

        var second = await Json(await Send(manager, HttpMethod.Post, applications, Payload(venueIds: [room.Id]), "competing-draft"));
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"{applications}/{second.GetProperty("id").GetInt32()}/submit", submit, "competing-submit")).StatusCode);
        var other = (await Json(await reviewer.GetAsync(queue))).EnumerateArray().Single(x => x.GetProperty("id").GetInt32() != bookingId);
        var otherId = other.GetProperty("id").GetInt32();
        var otherVersion = other.GetProperty("version").GetGuid();
        var roomDecision = new { version = otherVersion, venueIds = new[] { room.Id } };
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"{path}/review",
            new { expectedVersion = 2, decision = "REVISION_REQUESTED", reason = "Bổ sung mô tả" }, "revise-booking")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Put, $"/api/activity-bookings/{otherId}/decision", roomDecision, "room-still-reserved")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"{path}/submit", new { expectedVersion = 3 }, "booking-resubmit")).StatusCode);
        var resubmitted = (await Json(await reviewer.GetAsync(queue))).EnumerateArray().Where(x => x.GetProperty("id").GetInt32() != otherId).ToArray();
        var retained = Assert.Single(resubmitted);
        Assert.Equal(bookingId, retained.GetProperty("id").GetInt32());
        Assert.Equal("CONFIRMED", retained.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"{path}/review",
            new { expectedVersion = 4, decision = "REJECTED", reason = "Không duyệt" }, "reject-booking")).StatusCode);
        var cancelled = (await Json(await reviewer.GetAsync(queue))).EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == bookingId);
        Assert.Equal("CANCELLED", cancelled.GetProperty("status").GetString());
        Assert.False(cancelled.GetProperty("canManage").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Put, $"/api/activity-bookings/{otherId}/decision", roomDecision, "room-released")).StatusCode);
    }

    [Fact]
    public async Task HcmRoomsUseTheirOwnSiteAndAdminCanConfigureANewSite()
    {
        await using var f = await Fixture.Create(clubCampus: CampusCodes.HoChiMinh);
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        const string endpoint = "/api/activity-bookings/campuses/HCM/attendance-location";
        var input = new { building = "Cơ sở mới", latitude = 10.85, longitude = 106.81, createOnly = true };
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(manager, HttpMethod.Put, endpoint, input, "site-forbidden")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Put, endpoint, input, "new-site")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Put, endpoint, input, "duplicate-site")).StatusCode);
        var catalog = await Json(await manager.GetAsync("/api/activity-applications/venue-catalog?clubId=1"));
        var locations = catalog.GetProperty("attendanceLocations");
        Assert.Equal(10.8411276, locations.GetProperty("Tòa Hồ Sen").GetProperty("latitude").GetDouble());
        Assert.Equal(10.87534, locations.GetProperty("Nhà Văn hóa").GetProperty("latitude").GetDouble());
        Assert.Equal(10.85, locations.GetProperty("Cơ sở mới").GetProperty("latitude").GetDouble());
        await f.WithDb(async db =>
        {
            var hoSen = new CampusVenue { CampusCode = "HCM", Code = "HS-001", Building = "Tòa Hồ Sen" };
            var nvh = new CampusVenue { CampusCode = "HCM", Code = "NVH-301", Building = "Nhà Văn hóa" };
            var newSite = new CampusVenue { CampusCode = "HCM", Code = "SITE-01", Building = "Cơ sở mới" };
            db.AddRange(hoSen, nvh, newSite);
            await db.SaveChangesAsync();
            Assert.Equal(new ApplicationMapPoint(10.8411276, 106.809883), await CampusRoomLocations.ForRoomsAsync(db, "HCM", [hoSen.Id], default));
            Assert.Equal(new ApplicationMapPoint(10.87534, 106.80003), await CampusRoomLocations.ForRoomsAsync(db, "HCM", [nvh.Id], default));
            Assert.Equal(new ApplicationMapPoint(10.85, 106.81), await CampusRoomLocations.ForRoomsAsync(db, "HCM", [newSite.Id], default));
            Assert.Null(await CampusRoomLocations.ForRoomsAsync(db, "HCM", [hoSen.Id, nvh.Id], default));
        });
    }

    [Fact]
    public async Task PinnedApplicationAppliesItsDefaultOnsiteGeofence()
    {
        await using var f = await Fixture.Create();
        var (_, activityId) = await f.Approved();
        using var manager = f.Client(200);
        var start = Instant.AddDays(1);
        Guid version = default;
        await f.WithDb(async db =>
        {
            var application = await db.Set<ActivityApplication>().SingleAsync();
            var plan = JsonSerializer.Deserialize<ActivityApplicationInput>(application.ContentJson, ActivityActionHelpers.Json)!;
            application.ContentJson = JsonSerializer.Serialize(plan with { MapPoint = new(21, 105) }, ActivityActionHelpers.Json);
            var activity = await db.Activities.SingleAsync();
            version = activity.Version;
            activity.PublicationStatus = "PUBLISHED";
            var source = new ExperienceSourceSnapshot(activityId, 1, 0, "FA2026", activity.Title,
                start, start.AddDays(1), version, Guid.Empty, "PUBLISHED", false,
                new ContributionAttributes("T1", "Participant", "Club", "None", [new("Academic", 1m)]),
                new ExperiencePolicyReference(CampusPolicyVersion, "V1", "FA2026", null, null, "APPROVED", "PROJECT", 2, "REVERSE"));
            activity.ScoringSnapshotJson = JsonSerializer.Serialize(source, ActivityActionHelpers.Json);
            await db.SaveChangesAsync();
        });
        var policy = new AttendancePolicyRequest("ONSITE", start, start.AddMinutes(30), new(10, 106, 3000), true);
        var response = await Send(manager, HttpMethod.Post, $"/api/activities/{activityId}/sessions",
            new CreateActivitySessionsRequest(version, policy, start, start.AddHours(1)), "pinned-session");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await f.WithDb(async db =>
        {
            var session = await db.Sessions.SingleAsync();
            Assert.Equal(21d, session.Latitude);
            Assert.Equal(105d, session.Longitude);
            Assert.Equal(500d, session.RadiusMeters);
            var settings = new ConfigurationBuilder().Build();
            Assert.True(ActivityService.Services.AttendanceChallenge.InsideGeofence(session, new(21.0044, 105, 10), settings));
            Assert.False(ActivityService.Services.AttendanceChallenge.InsideGeofence(session, new(21.0046, 105, 10), settings));
        });
    }

    [Theory]
    [InlineData(false, 50, 250)]
    [InlineData(false, 0, 150)]
    [InlineData(true, 0, 0)]
    public async Task FixedApplicationWithOnlyHostCanSubmitWithOrWithoutXp(bool withoutXp, int attendanceXp, int expectedBudget)
    {
        await using var f = await Fixture.Create();
        using var manager = f.Client(200);
        var payload = JsonSerializer.SerializeToNode(Payload())!;
        payload["fixedActionXp"] = true;
        payload["withoutXp"] = withoutXp;
        payload["mapPoint"] = new JsonObject { ["latitude"] = 21.0, ["longitude"] = 105.0 };
        payload["location"] = "  FPTU Campus Hà Nội  ";
        payload["includeStaff"] = false;
        payload["objectives"] = new JsonArray("Prototyping · Build a prototype", "Present the result");
        payload["objectiveDetails"] = new JsonArray(
            new JsonObject { ["title"] = "Prototyping", ["description"] = "Build a prototype" },
            new JsonObject { ["title"] = "", ["description"] = "Present the result" });
        payload["objective"] = "";
        var checkIn = payload["actions"]![0]!;
        checkIn["contributionRole"] = "Participant";
        checkIn["verificationMethod"] = "ATTENDANCE";
        checkIn["basePoints"] = attendanceXp;
        var host = checkIn.DeepClone();
        host["clientId"] = "lead";
        host["verificationMethod"] = "WORK_REVIEW";
        host["contributionRole"] = "Leader";
        host["expectedPeople"] = 1;
        host["basePoints"] = 75;
        payload["actions"]!.AsArray().Add(host);
        var custom = host.DeepClone();
        custom["clientId"] = "limited";
        custom["contributionRole"] = "Contributor";
        custom["hasPeopleLimit"] = true;
        payload["actions"]!.AsArray().Add(custom);
        if (withoutXp)
            foreach (var action in payload["actions"]!.AsArray()) action!["basePoints"] = 0;
        var staffing = payload["staffing"]!.AsArray();
        staffing.RemoveAt(1);
        staffing[0]!["actionClientId"] = "lead";
        var unfinished = payload.DeepClone();
        unfinished["title"] = "";
        unfinished["activityType"] = "";
        unfinished["actions"]![0]!["basePoints"] = 0;
        var unfinishedResponse = await Send(manager, HttpMethod.Post, "/api/activity-applications", unfinished, "fixed-unspecified-draft");
        Assert.Equal(HttpStatusCode.Created, unfinishedResponse.StatusCode);
        var created = await Send(manager, HttpMethod.Post, "/api/activity-applications", payload, "fixed-create");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var draft = await Json(created);
        Assert.Equal(JsonValueKind.Null, draft.GetProperty("policyVersion").ValueKind);
        var reopened = await Json(await manager.GetAsync($"/api/activity-applications/{draft.GetProperty("id").GetInt32()}"));
        var objective = reopened.GetProperty("objectiveDetails")[0];
        Assert.Equal("Prototyping", objective.GetProperty("title").GetString());
        Assert.Equal("Build a prototype", objective.GetProperty("description").GetString());
        Assert.Equal("FPTU Campus Hà Nội", reopened.GetProperty("location").GetString());
        Assert.True(reopened.GetProperty("actions")[2].GetProperty("hasPeopleLimit").GetBoolean());
        var submitted = await Send(manager, HttpMethod.Post, $"/api/activity-applications/{draft.GetProperty("id").GetInt32()}/submit",
            new { expectedVersion = 1 }, "fixed-submit");
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var result = await Json(submitted);
        Assert.Equal(withoutXp, result.GetProperty("withoutXp").GetBoolean());
        if (withoutXp)
        {
            Assert.Equal(JsonValueKind.Null, result.GetProperty("policyVersion").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("rawBudget").ValueKind);
        }
        else
        {
            Assert.Equal(CampusPolicyVersion, result.GetProperty("policyVersion").GetGuid());
            Assert.Equal(expectedBudget, result.GetProperty("rawBudget").GetDecimal());
        }
        Assert.Equal(attendanceXp, result.GetProperty("actions")[0].GetProperty("basePoints").GetDecimal());
        Assert.Equal(1, result.GetProperty("actions")[1].GetProperty("maxAwardCount").GetInt32());
        Assert.Equal(1, result.GetProperty("actions")[2].GetProperty("maxAwardCount").GetInt32());
        Assert.Equal(2, result.GetProperty("objectives").GetArrayLength());
        Assert.Equal("Prototyping · Build a prototype", result.GetProperty("objectives")[0].GetString());
        Assert.Equal(21.0, result.GetProperty("mapPoint").GetProperty("latitude").GetDouble());
    }

    [Fact]
    public async Task Application_AwardLimitsBelowPlanCanBeSubmittedButRequireRevisionBeforeApproval()
    {
        await using var f = await Fixture.Create();
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        var payload = JsonSerializer.SerializeToNode(Payload())!;
        payload["actions"]![0]!["expectedOccurrencesPerPerson"] = 2;
        var created = await Send(manager, HttpMethod.Post, "/api/activity-applications", payload, "create");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await Json(created)).GetProperty("id").GetInt32();
        var path = $"/api/activity-applications/{id}";

        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"{path}/submit",
            new { expectedVersion = 1 }, "submit")).StatusCode);
        var blocked = await Send(reviewer, HttpMethod.Post, $"{path}/review",
            new { expectedVersion = 2, decision = "APPROVED" }, "approve-low-cap");
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("ACTION_AWARD_LIMIT_BELOW_PLAN", (await Json(blocked)).GetProperty("code").GetString());
        await f.WithDb(async db => Assert.Empty(await db.Activities.ToListAsync()));

        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"{path}/review",
            new { expectedVersion = 2, decision = "REVISION_REQUESTED", reason = "Adjust award limits" }, "return")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, path,
            Payload(version: 3), "revise")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"{path}/submit",
            new { expectedVersion = 4 }, "resubmit")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"{path}/review",
            new { expectedVersion = 5, decision = "APPROVED" }, "approve-revised")).StatusCode);
    }

    [Fact]
    public async Task Application_ApprovalUsesCampusFundingAndChecksReceiptCampus()
    {
        await using var f = await Fixture.Create();
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        var created = await Send(manager, HttpMethod.Post, "/api/activity-applications", Payload(), "shared-fund-draft");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await Json(created)).GetProperty("id").GetInt32();
        var path = $"/api/activity-applications/{id}";
        var submitted = await Send(manager, HttpMethod.Post, path + "/submit", new { expectedVersion = 1 }, "shared-fund-submit");
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        await f.WithDb(async db =>
        {
            var row = await db.Set<ActivityApplication>().SingleAsync();
            var content = JsonSerializer.Deserialize<ActivityApplicationInput>(row.ContentJson, ActivityActionHelpers.Json)!;
            row.ContentJson = JsonSerializer.Serialize(content with
            {
                RawBudget = 50,
                PolicyVersion = CampusPolicyVersion,
                FundingAttributes = new("T1", "Participant", "Club", "None", [new("Academic", 1m)])
            }, ActivityActionHelpers.Json);
            await db.SaveChangesAsync();
        });
        var reviewQueue = await Json(await reviewer.GetAsync("/api/activity-applications/review-queue"));
        var fundedItem = Assert.Single(reviewQueue.GetProperty("items").EnumerateArray());
        Assert.Equal(50m, fundedItem.GetProperty("rawBudget").GetDecimal());
        Assert.Equal(Instant.AddDays(1), fundedItem.GetProperty("startTimeUtc").GetDateTimeOffset());
        var receiptId = Guid.NewGuid();
        f.FundingReceipt = request => new(receiptId, 0, "HCM", "FA2026",
            request.SourceKey, request.ExpectedSourceVersion, CampusPolicyVersion, 50, "RESERVED");
        var decision = new { expectedVersion = 2, decision = "APPROVED" };
        var denied = await Send(reviewer, HttpMethod.Post, path + "/review", decision, "foreign-funding-receipt");
        Assert.Equal(HttpStatusCode.BadGateway, denied.StatusCode);
        await f.WithDb(async db => Assert.False(await db.Activities.AnyAsync()));

        var previous = f.FundingReceipt;
        f.FundingReceipt = request => previous(request) with { CampusCode = "HN" };
        var approved = await Send(reviewer, HttpMethod.Post, path + "/review", decision, "campus-funding-receipt");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        await f.WithDb(async db =>
        {
            var row = await db.Activities.SingleAsync();
            Assert.Equal(1, row.ClubId);
            Assert.Equal(receiptId, row.FundingReservationId);
            Assert.Equal(50, row.RawBudget);
        });
    }

    [Fact]
    public async Task Application_DraftSubmitRevisionReviewPreservesHistoryAndCreatesOneUnpublishedActivityWithoutPoints()
    {
        await using var f = await Fixture.Create();
        using var manager = f.Client(200);
        var created = await Send(manager, HttpMethod.Post, "/api/activity-applications", Payload(), "create");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var value = await Json(created); var id = value.GetProperty("id").GetInt32();
        Assert.Equal(1, value.GetProperty("version").GetInt32());
        Assert.Equal(JsonValueKind.Null, value.GetProperty("expectedRawXp").ValueKind);
        Assert.Equal("DEFERRED_BY_PRODUCT_OWNER", value.GetProperty("scoringStatus").GetString());
        Assert.Equal(id, (await Json(await Send(manager, HttpMethod.Post, "/api/activity-applications", Payload(), "create"))).GetProperty("id").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Post, "/api/activity-applications", Payload(title: "Different"), "create")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"/api/activity-applications/{id}/submit", new { expectedVersion = 1 }, "submit1")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Patch, $"/api/activity-applications/{id}", Payload(version: 2), "locked")).StatusCode);
        using var reviewer = f.Client(202);
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"/api/activity-applications/{id}/review", new { expectedVersion = 2, decision = "REVISION_REQUESTED", reason = "Clarify scope" }, "review1")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, $"/api/activity-applications/{id}", Payload(title: "Revised", version: 3), "edit")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"/api/activity-applications/{id}/submit", new { expectedVersion = 4 }, "submit2")).StatusCode);
        var decision = new { expectedVersion = 5, decision = "APPROVED", reason = "Operational approval; no points" };
        var approved = await Send(reviewer, HttpMethod.Post, $"/api/activity-applications/{id}/review", decision, "approve");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var activity = (await Json(approved)).GetProperty("activityId").GetInt32();
        Assert.Equal(activity, (await Json(await Send(reviewer, HttpMethod.Post, $"/api/activity-applications/{id}/review", decision, "approve"))).GetProperty("activityId").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Post, $"/api/activity-applications/{id}/review", decision, "another-key")).StatusCode);
        var history = await Json(await manager.GetAsync($"/api/activity-applications/{id}/history"));
        Assert.Equal(6, history.GetProperty("items").GetArrayLength());
        Assert.Contains("Workshop", history.GetProperty("items")[0].GetProperty("content").GetString());
        Assert.Equal(2, history.GetProperty("items")[5].GetProperty("revision").GetInt32());
        await f.WithDb(async db =>
        {
            var row = await db.Activities.SingleAsync(); Assert.Equal("DRAFT", row.PublicationStatus);
            Assert.Null(row.PolicyVersion); Assert.Null(row.ScoringSnapshotJson);
            Assert.Equal(1, await db.Set<ActivityExecution>().CountAsync());
            Assert.Equal(1, await db.Set<ActivityActionRule>().CountAsync());
            var staffing = await db.Set<ActivityStaffAssignment>().OrderBy(x => x.UserId).ToArrayAsync();
            Assert.Collection(staffing,
                host => { Assert.Equal(901, host.UserId); Assert.Equal("HOST", host.AssignmentKind); },
                staff => { Assert.Equal(902, staff.UserId); Assert.Equal("STAFF", staff.AssignmentKind); });
            Assert.Empty(await db.OutboxMessages.Where(x => x.EventType != "recommendation.source.changed").ToArrayAsync());
        });
    }

    [Fact]
    public async Task Application_RequiresEligibleInternalRolesAndEntersOnlyTheScopedReviewQueue()
    {
        await using var f = await Fixture.Create();
        using var manager = f.Client(200); using var reviewer = f.Client(202); using var otherCampus = f.Client(203);
        const string queue = "/api/activity-applications/review-queue";
        var draft = await Json(await Send(manager, HttpMethod.Post, "/api/activity-applications", Payload(includeStaffing: false), "draft"));
        var id = draft.GetProperty("id").GetInt32();
        var url = $"/api/activity-applications/{id}";
        Assert.Equal(0, (await Json(await reviewer.GetAsync(queue))).GetProperty("totalItems").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync(queue)).StatusCode);
        var missing = await Send(manager, HttpMethod.Post, url + "/submit", new { expectedVersion = 1 }, "missing");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("STAFFING_REQUIRED", (await Json(missing)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, url, Payload(version: 1, swapStaffing: true), "swapped")).StatusCode);
        var wrongRole = await Send(manager, HttpMethod.Post, url + "/submit", new { expectedVersion = 2 }, "wrong-role");
        Assert.Equal(HttpStatusCode.Conflict, wrongRole.StatusCode);
        Assert.Equal("STAFFING_MEMBER_INELIGIBLE", (await Json(wrongRole)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, url, Payload(version: 2), "correct")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, url + "/submit", new { expectedVersion = 3 }, "submit")).StatusCode);
        var pending = (await Json(await reviewer.GetAsync(queue))).GetProperty("items");
        var unfundedItem = Assert.Single(pending.EnumerateArray());
        Assert.Equal(id, unfundedItem.GetProperty("id").GetInt32());
        Assert.Equal(JsonValueKind.Null, unfundedItem.GetProperty("rawBudget").ValueKind);
        Assert.Equal(Instant.AddDays(1), unfundedItem.GetProperty("startTimeUtc").GetDateTimeOffset());
        Assert.Equal(0, (await Json(await otherCampus.GetAsync(queue))).GetProperty("totalItems").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, url + "/review",
            new { expectedVersion = 4, decision = "APPROVED" }, "approve")).StatusCode);
        Assert.Equal(0, (await Json(await reviewer.GetAsync(queue))).GetProperty("totalItems").GetInt32());
    }

    [Theory]
    [InlineData(100, HttpStatusCode.Forbidden)]
    [InlineData(201, HttpStatusCode.Forbidden)]
    [InlineData(203, HttpStatusCode.Forbidden)]
    public async Task Application_CreationRequiresCurrentManagerAndCampus(int actor, HttpStatusCode expected)
    {
        await using var f = await Fixture.Create(); using var client = f.Client(actor);
        Assert.Equal(expected, (await Send(client, HttpMethod.Post, "/api/activity-applications", Payload(), "x")).StatusCode);
        await f.WithDb(async db => Assert.Empty(await db.Set<ActivityApplication>().ToArrayAsync()));
    }

    [Theory]
    [InlineData("{\"clubId\":1,\"clubId\":2}")]
    [InlineData("{\"clubId\":1,\"expectedRawXp\":999}")]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task Application_RejectsDuplicateUnknownAndMalformedJson(string body)
    {
        await using var f = await Fixture.Create(); using var manager = f.Client(200);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/activity-applications")
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", "x");
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Application_RejectsUnboundedCountsMissingKeyInvalidSemesterAndMissingAuthority()
    {
        await using var f = await Fixture.Create(); using var manager = f.Client(200);
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PostAsJsonAsync("/api/activity-applications", Payload())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(manager, HttpMethod.Post, "/api/activity-applications", Payload(capacity: 1000001), "large")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Post, "/api/activity-applications", Payload(period: "unknown"), "period")).StatusCode);
        using var huge = new HttpRequestMessage(HttpMethod.Post, "/api/activity-applications")
        { Content = new StringContent("{\"title\":\"" + new string('x', 270000) + "\"}", Encoding.UTF8, "application/json") };
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await manager.SendAsync(huge)).StatusCode);
        f.AuthorityAvailable = false;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(manager, HttpMethod.Post, "/api/activity-applications", Payload(), "outage")).StatusCode);
    }

    [Fact]
    public async Task Application_CannotReadOtherClubReviewOwnApplicationOrReplayAfterRevocation()
    {
        await using var f = await Fixture.Create(); var (id, _) = await f.Approved();
        using var outsider = f.Client(201); using var student = f.Client(100);
        Assert.Equal(HttpStatusCode.NotFound, (await student.GetAsync($"/api/activity-applications/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/api/activity-applications/{id}/history")).StatusCode);
        using var wrongCampus = f.Client(203);
        Assert.Equal(HttpStatusCode.Forbidden, (await wrongCampus.GetAsync($"/api/activity-applications/{id}")).StatusCode);
        using var selfReviewer = f.Client(200, AuthRoles.StudentAffairsAdmin);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(selfReviewer, HttpMethod.Post, $"/api/activity-applications/{id}/review", new { expectedVersion = 3, decision = "APPROVED" }, "self")).StatusCode);
        f.ManagerEnabled = false; using var manager = f.Client(200);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(manager, HttpMethod.Post, $"/api/activity-applications/{id}/submit", new { expectedVersion = 1 }, "submit")).StatusCode);
    }

    [Fact]
    public async Task Staffing_RecruitmentAndWorkspaceUseSameIdsJoinIsSelfOnlyCapacitySafeAndVersioned()
    {
        await using var f = await Fixture.Create(); var (_, activity) = await f.Approved(); using var manager = f.Client(200);
        var staffing = await Json(await manager.GetAsync($"/api/activities/{activity}/staffing"));
        var rule = staffing.GetProperty("actions")[0].GetProperty("id").GetInt32();
        Assert.True(rule > 0);
        using var student = f.Client(100);
        Assert.Equal(HttpStatusCode.NotFound, (await student.GetAsync($"/api/activities/{activity}/staffing")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, $"/api/activities/{activity}/publication", new { isPublished = true, expectedVersion = 1 }, "publish")).StatusCode);
        var recruitment = await Send(manager, HttpMethod.Post, $"/api/activities/{activity}/recruitment", new
        {
            title = "Staff",
            description = "Support",
            visibility = "PUBLIC",
            eligibility = "SCHOOL_STUDENTS",
            expectedVersion = 2,
            positions = new[] { new { actionRuleId = rule, capacity = 1, assignmentKind = "STAFF" } }
        }, "recruit");
        Assert.Equal(HttpStatusCode.OK, recruitment.StatusCode);
        var rid = (await Json(recruitment)).GetProperty("id").GetGuid();
        var list = await Json(await student.GetAsync("/api/clubs/1/activity-recruitments"));
        Assert.Equal(rid, list.GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, $"/api/activities/{activity}/recruitment/status", new { expectedVersion = 3, status = "OPEN" }, "open")).StatusCode);
        staffing = await Json(await student.GetAsync($"/api/activities/{activity}/staffing"));
        Assert.Empty(staffing.GetProperty("assignments").EnumerateArray());
        Assert.Empty(staffing.GetProperty("eligibleAssignees").EnumerateArray());
        var position = staffing.GetProperty("recruitment").GetProperty("positions")[0].GetProperty("id").GetGuid();
        var join = $"/api/activities/{activity}/recruitment/positions/{position}/join";
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(student, HttpMethod.Post, join, new { expectedVersion = 4, userId = 101 }, "forged")).StatusCode);
        var joined = await Send(student, HttpMethod.Post, join, new { expectedVersion = 4 }, "join"); Assert.Equal(HttpStatusCode.OK, joined.StatusCode);
        var joinedValue = await Json(joined);
        var application = joinedValue.GetProperty("id").GetGuid();
        Assert.Equal("PENDING", joinedValue.GetProperty("status").GetString());
        Assert.False(joinedValue.TryGetProperty("assignmentId", out _));
        Assert.Equal(application, (await Json(await Send(student, HttpMethod.Post, join, new { expectedVersion = 4 }, "join"))).GetProperty("id").GetGuid());
        await f.WithDb(async db => Assert.Empty(await db.Set<ActivityStaffAssignment>().ToArrayAsync()));
        var mine = await Json(await student.GetAsync($"/api/activities/{activity}/staffing"));
        Assert.Equal("PENDING", mine.GetProperty("recruitment").GetProperty("positions")[0].GetProperty("myApplication").GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(student, HttpMethod.Post, join, new { expectedVersion = 5 }, "duplicate")).StatusCode);
        var review = $"/api/activities/{activity}/recruitment/applications/{application}/review";
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(student, HttpMethod.Post, review, new { expectedVersion = 5, applicationVersion = 1, decision = "APPROVED" }, "self-review")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Post, review, new { expectedVersion = 4, applicationVersion = 1, decision = "APPROVED" }, "stale")).StatusCode);
        var decision = new { expectedVersion = 5, applicationVersion = 1, decision = "APPROVED" };
        var accepted = await Send(manager, HttpMethod.Post, review, decision, "approve");
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var assignment = (await Json(accepted)).GetProperty("assignmentId").GetGuid();
        Assert.Equal(assignment, (await Json(await Send(manager, HttpMethod.Post, review, decision, "approve"))).GetProperty("assignmentId").GetGuid());
        f.ManagerEnabled = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(manager, HttpMethod.Post, review, decision, "approve")).StatusCode);
        f.ManagerEnabled = true;
        using var second = f.Client(101);
        var outsiderView = await Json(await second.GetAsync($"/api/activities/{activity}/staffing"));
        Assert.Empty(outsiderView.GetProperty("assignments").EnumerateArray());
        Assert.Empty(outsiderView.GetProperty("applications").EnumerateArray());
        Assert.Single(outsiderView.GetProperty("publicAssignments").EnumerateArray());
        Assert.False(outsiderView.GetProperty("publicAssignments")[0].TryGetProperty("userId", out _));
        Assert.False(outsiderView.GetProperty("publicAssignments")[0].TryGetProperty("completions", out _));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(second, HttpMethod.Post, join, new { expectedVersion = 6 }, "seat")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Patch, $"/api/activities/{activity}/publication", new { isPublished = false, expectedVersion = 2 }, "hide-used")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"/api/activities/{activity}/assignments/{assignment}/cancel", new { expectedVersion = 6 }, "cancel")).StatusCode);
        var next = await Send(second, HttpMethod.Post, join, new { expectedVersion = 7 }, "seat-after-cancel");
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var nextId = (await Json(next)).GetProperty("id").GetGuid();
        var nextReview = $"/api/activities/{activity}/recruitment/applications/{nextId}/review";
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(manager, HttpMethod.Post, nextReview, new { expectedVersion = 8, applicationVersion = 1, decision = "REJECTED" }, "reason-required")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, nextReview, new { expectedVersion = 8, applicationVersion = 1, decision = "REJECTED", reason = "Chọn ứng viên khác" }, "reject")).StatusCode);
        await f.WithDb(async db =>
        {
            Assert.Equal(1, await db.Set<ActivityStaffAssignment>().CountAsync());
            Assert.Equal(0, await db.Set<ActivityStaffAssignment>().CountAsync(x => x.Status != "REMOVED"));
            Assert.Equal("REJECTED", (await db.Set<ActivityRecruitmentApplication>().SingleAsync(x => x.Id == nextId)).Status);
            Assert.Empty(await db.OutboxMessages.Where(x => x.EventType != "recommendation.source.changed").ToArrayAsync());
        });
    }

    [Fact]
    public async Task Staffing_PrivateRecruitmentStaysPrivateAndLegacyLifecycleCannotBypassApprovedDossier()
    {
        await using var f = await Fixture.Create(); var (_, activity) = await f.Approved(); using var manager = f.Client(200);
        var staffing = await Json(await manager.GetAsync($"/api/activities/{activity}/staffing")); var rule = staffing.GetProperty("actions")[0].GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, $"/api/activities/{activity}/publication", new { isPublished = true, expectedVersion = 1 }, "publish")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"/api/activities/{activity}/recruitment", new
        {
            title = "Private",
            visibility = "PRIVATE",
            eligibility = "CLUB_MEMBERS",
            expectedVersion = 2,
            positions = new[] { new { actionRuleId = rule, capacity = 1, assignmentKind = "HOST" } }
        }, "recruit")).StatusCode);
        using var nonmember = f.Client(101);
        Assert.Empty((await Json(await nonmember.GetAsync("/api/clubs/1/activity-recruitments"))).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await nonmember.GetAsync($"/api/activities/{activity}/staffing")).StatusCode);
        await f.WithDb(async db =>
        {
            var activityRow = await db.Activities.SingleAsync();
            Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Put, $"/api/activities/{activity}", new
            { operation = "UPDATE", expectedVersion = activityRow.Version, title = "Bypass" }, "legacy")).StatusCode);
        });
    }

    [Fact]
    public async Task Staffing_CompletionVerificationRequiresIndependentCurrentCapabilityAndNeverAwardsPoints()
    {
        await using var f = await Fixture.Create(); var (_, activity) = await f.Approved(); using var manager = f.Client(200);
        var staffing = await Json(await manager.GetAsync($"/api/activities/{activity}/staffing")); var rule = staffing.GetProperty("actions")[0].GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, $"/api/activities/{activity}/publication", new { isPublished = true, expectedVersion = 1 }, "publish")).StatusCode);
        var assigned = await Send(manager, HttpMethod.Post, $"/api/activities/{activity}/assignments", new { expectedVersion = 2, userId = 100, actionRuleId = rule, assignmentKind = "HOST" }, "assign");
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode); var assignment = (await Json(assigned)).GetProperty("id").GetGuid();
        f.Clock.Utc = Instant.AddDays(2);
        using var student = f.Client(100);
        var resourceId = Guid.NewGuid();
        await f.WithDb(async db => { db.Add(new ActivityResource { Id = resourceId, ActivityId = activity, Title = "Kết quả", Url = "https://example.test/evidence.pdf", Kind = "DOCUMENT", Visibility = "CLUB", UploadedByUserId = 200, CreatedAtUtc = Instant, UpdatedAtUtc = Instant }); await db.SaveChangesAsync(); });
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(student, HttpMethod.Post, $"/api/activities/{activity}/assignments/{assignment}/completions", new
        { expectedVersion = 3, occurrenceKey = "output-1", occurrenceLabel = "First output", evidence = "Delivered", resourceIds = new[] { Guid.NewGuid() } }, "invalid-resource")).StatusCode);
        var completed = await Send(student, HttpMethod.Post, $"/api/activities/{activity}/assignments/{assignment}/completions", new
        { expectedVersion = 3, occurrenceKey = "output-1", occurrenceLabel = "First output", evidence = "Delivered and documented", resourceIds = new[] { resourceId } }, "completion");
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode); var completion = (await Json(completed)).GetProperty("id").GetGuid();
        var own = await Json(await student.GetAsync($"/api/activities/{activity}/staffing"));
        Assert.Equal(resourceId, own.GetProperty("assignments")[0].GetProperty("completions")[0].GetProperty("resources")[0].GetProperty("id").GetGuid());
        var verify = $"/api/activities/{activity}/action-completions/{completion}/verify";
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(student, HttpMethod.Post, verify, new { expectedVersion = 4, completionVersion = 1 }, "self")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(manager, HttpMethod.Post, verify, new { expectedVersion = 4, completionVersion = 1 }, "manager")).StatusCode);
        using var verifier = f.Client(300);
        var verified = await Send(verifier, HttpMethod.Post, verify, new { expectedVersion = 4, completionVersion = 1 }, "verify");
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        var receipt = await Json(verified); Assert.False(receipt.GetProperty("canAwardPoints").GetBoolean());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("awardedRawXp").ValueKind);
        Assert.Equal(HttpStatusCode.OK, (await Send(verifier, HttpMethod.Post, verify, new { expectedVersion = 4, completionVersion = 1 }, "verify")).StatusCode);
        f.VerifierEnabled = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(verifier, HttpMethod.Post, verify, new { expectedVersion = 4, completionVersion = 1 }, "verify")).StatusCode);
        await f.WithDb(async db =>
        {
            var row = await db.Set<ActivityActionCompletion>().SingleAsync(); Assert.Equal("VERIFIED", row.Status); Assert.Equal(300, row.VerifiedBy);
            Assert.Single(await db.Set<ActivityExecutionAudit>().Where(x => x.Action == "COMPLETION_VERIFIED_WITHOUT_POINTS").ToArrayAsync());
            Assert.Empty(await db.OutboxMessages.Where(x => x.EventType != "recommendation.source.changed").ToArrayAsync());
        });
    }

    [Fact]
    public async Task Publication_GetReturnsIntegerPublicationMetadataWhileKeepingLegacyGuidVersion()
    {
        await using var f = await Fixture.Create(sql: true); var (application, activity) = await f.Approved(); using var manager = f.Client(200);
        var raw = await Json(await manager.GetAsync($"/api/activities/{activity}"));
        Assert.Equal(1, raw.GetProperty("publicationVersion").GetInt32()); Assert.False(raw.GetProperty("isPublished").GetBoolean());
        Assert.Equal(application, raw.GetProperty("sourceApplicationId").GetInt32()); Assert.True(raw.GetProperty("publicationCapabilities").GetProperty("canManage").GetBoolean());
        Assert.NotEqual(Guid.Empty, raw.GetProperty("version").GetGuid());
        Assert.False(raw.TryGetProperty("publicationStatus", out _)); // FE chooses the action bool API, not legacy PUBLISH/CLOSE.
        var list = await Json(await manager.GetAsync("/api/activities?clubId=1"));
        Assert.Equal(1, list[0].GetProperty("publicationVersion").GetInt32());
        f.SemesterActive = false;
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Patch, $"/api/activities/{activity}/publication", new { isPublished = true, expectedVersion = 1 }, "inactive")).StatusCode);
        raw = await Json(await manager.GetAsync($"/api/activities/{activity}"));
        Assert.False(raw.GetProperty("publicationCapabilities").GetProperty("canManage").GetBoolean());
    }

    [Fact]
    public async Task Attendance_ManualClaimRequiresAttendanceAuthorityAndDoesNotCreateScoredAttendanceOrAwards()
    {
        await using var f = await Fixture.Create(); var (_, activity) = await f.Approved("ATTENDANCE"); using var manager = f.Client(200);
        var data = await Json(await manager.GetAsync($"/api/activities/{activity}/staffing")); var rule = data.GetProperty("actions")[0].GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, $"/api/activities/{activity}/publication", new { isPublished = true, expectedVersion = 1 }, "publish")).StatusCode);
        var assigned = await Send(manager, HttpMethod.Post, $"/api/activities/{activity}/assignments", new { userId = 100, actionRuleId = rule, assignmentKind = "STAFF", expectedVersion = 2 }, "assign");
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode); var assignment = (await Json(assigned)).GetProperty("id").GetGuid();
        f.Clock.Utc = Instant.AddDays(2); using var student = f.Client(100);
        var claim = new { expectedVersion = 3, occurrenceKey = "meeting-1", occurrenceLabel = "Attendance", evidence = "Please independently confirm my attendance" };
        Assert.Equal(HttpStatusCode.Conflict, (await Send(student, HttpMethod.Post, $"/api/activities/{activity}/assignments/{assignment}/completions", claim, "wrong-source")).StatusCode);
        var response = await Send(student, HttpMethod.Post, $"/api/activities/{activity}/assignments/{assignment}/attendance-claims", claim, "claim");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); var completion = (await Json(response)).GetProperty("id").GetGuid();
        using var verifier = f.Client(300); f.AttendanceVerification = false;
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(verifier, HttpMethod.Post, $"/api/activities/{activity}/action-completions/{completion}/verify", new { expectedVersion = 4, completionVersion = 1 }, "work-only")).StatusCode);
        f.AttendanceVerification = true;
        Assert.Equal(HttpStatusCode.OK, (await Send(verifier, HttpMethod.Post, $"/api/activities/{activity}/action-completions/{completion}/verify", new { expectedVersion = 4, completionVersion = 1 }, "attendance-verifier")).StatusCode);
        await f.WithDb(async db =>
        {
            Assert.Equal("VERIFIED", (await db.Set<ActivityActionCompletion>().SingleAsync()).Status);
            Assert.Empty(await db.ActivityAttendances.ToArrayAsync()); Assert.Empty(await db.OutboxMessages.Where(x => x.EventType != "recommendation.source.changed").ToArrayAsync());
        });
    }

    private static object Payload(string title = "Workshop", int? version = null, string period = "FA2026", int capacity = 2,
        string method = "WORK_REVIEW", bool includeStaffing = true, bool swapStaffing = false, int[]? venueIds = null,
        string? activityType = ExperienceCategories.Academic, DiscoveryTagSelection? tagSelection = null, bool? isContest = null) => new
        {
            clubId = 1,
            period,
            title,
            activityType,
            isContest,
            tagSelection,
            description = "Workshop description",
            objective = "Learn together",
            location = "Hall",
            venueIds,
            startTimeUtc = Instant.AddDays(1),
            endTimeUtc = Instant.AddDays(3),
            scale = "Club",
            independentActionsConfirmed = true,
            actions = new[] { new { clientId = "work", name = "Produce output", basePoints = 50m, contributionRole = "Contributor",
            scaleSource = "ACTIVITY", scale = (string?)null, expectedPeople = capacity, expectedOccurrencesPerPerson = 1,
            maxAwardsPerPerson = 1, maxAwardCount = capacity, verificationMethod = method, completionMode = "FULL_ONLY", stackingRule = "ADDITIVE" } },
            recruitment = (object?)null,
            staffing = includeStaffing ? new[]
        {
            new { userId = swapStaffing ? 902 : 901, actionClientId = "work", assignmentKind = "HOST" },
            new { userId = swapStaffing ? 901 : 902, actionClientId = "work", assignmentKind = "STAFF" }
        } : null,
            expectedVersion = version
        };
    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, object body, string key)
    {
        var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key); return client.SendAsync(request);
    }
    private static Task<JsonElement> Json(HttpResponseMessage response) => response.Content.ReadFromJsonAsync<JsonElement>();

    [Fact]
    public async Task Application_ApprovalReasonIsOptionalAndPublicationFlagIsRequired()
    {
        await using var f = await Fixture.Create(); using var manager = f.Client(200); using var reviewer = f.Client(202);
        var id = (await Json(await Send(manager, HttpMethod.Post, "/api/activity-applications", Payload(), "new"))).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"/api/activity-applications/{id}/submit", new { expectedVersion = 1 }, "submit")).StatusCode);
        var approved = await Send(reviewer, HttpMethod.Post, $"/api/activity-applications/{id}/review", new { expectedVersion = 2, decision = "APPROVED" }, "approve");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var activity = (await Json(approved)).GetProperty("activityId").GetInt32();
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(manager, HttpMethod.Patch, $"/api/activities/{activity}/publication", new { expectedVersion = 1 }, "missing-flag")).StatusCode);
        var path = $"/api/activities/{activity}/publication";
        var opens = Instant.AddHours(1);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(manager, HttpMethod.Patch, path,
            new { isPublished = true, expectedVersion = 1, registrationOpensAt = opens, registrationClosesAt = Instant.AddDays(2) },
            "late-registration-close")).StatusCode);
        var closes = Instant.AddDays(1);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, path,
            new { isPublished = true, expectedVersion = 1, registrationOpensAt = opens, registrationClosesAt = closes },
            "valid-registration-window")).StatusCode);
        var published = await manager.GetFromJsonAsync<JsonElement>($"/api/activities/{activity}");
        Assert.Equal(opens, published.GetProperty("registrationOpensAt").GetDateTimeOffset());
        Assert.Equal(closes, published.GetProperty("registrationClosesAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task SchedulingPublicationKeepsTheActivityPrivate()
    {
        await using var f = await Fixture.Create();
        var (_, activityId) = await f.Approved();
        using var manager = f.Client(200);
        var publishAt = Instant.AddHours(1);
        var response = await Send(manager, HttpMethod.Patch, $"/api/activities/{activityId}/publication",
            new
            {
                isPublished = true,
                expectedVersion = 1,
                publishAtUtc = publishAt,
                registrationOpensAt = publishAt.AddHours(1),
                registrationClosesAt = Instant.AddDays(1)
            },
            "schedule-publication");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var scheduled = await Json(response);
        Assert.False(scheduled.GetProperty("isPublished").GetBoolean());
        Assert.Equal(publishAt, scheduled.GetProperty("publishAtUtc").GetDateTimeOffset());

        await f.WithDb(async db =>
        {
            var execution = await db.Set<ActivityExecution>().SingleAsync();
            Assert.False(execution.IsPublished);
            Assert.Equal(publishAt, execution.PublishAtUtc);
            Assert.Equal("DRAFT", (await db.Activities.SingleAsync()).PublicationStatus);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RescheduleKeepsTheApprovedDatesUntilReviewAndExpiresAtFortyEightHours(bool expired)
    {
        await using var f = await Fixture.Create();
        var (_, id) = await f.Approved();
        var originalStart = Instant.AddDays(3);
        Guid version = default;
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.SingleAsync();
            activity.StartTimeUtc = originalStart;
            activity.EndTimeUtc = originalStart.AddHours(2);
            version = activity.Version;
            await db.SaveChangesAsync();
        });
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        var path = $"/api/activities/{id}/reschedule-requests";
        var newStart = originalStart.AddDays(1);
        var created = await Send(manager, HttpMethod.Post, path,
            new { expectedActivityVersion = version, startTimeUtc = newStart, endTimeUtc = newStart.AddHours(2), reason = "Venue change" },
            "request-new-dates");
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var request = await Json(created);
        var deadline = originalStart.AddDays(-2);
        Assert.Equal(deadline, request.GetProperty("reviewDeadlineUtc").GetDateTimeOffset());
        await f.WithDb(async db => Assert.Equal(originalStart, (await db.Activities.SingleAsync()).StartTimeUtc));

        f.Clock.Utc = expired ? deadline : deadline.AddSeconds(-1);
        var listing = await reviewer.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(expired ? "EXPIRED" : "PENDING", listing.GetProperty("items")[0].GetProperty("status").GetString());
        var reviewed = await Send(reviewer, HttpMethod.Post, $"{path}/{request.GetProperty("id").GetGuid()}/review",
            new { expectedVersion = request.GetProperty("version").GetGuid(), decision = "APPROVED" }, "review-new-dates");
        Assert.Equal(expired ? HttpStatusCode.Conflict : HttpStatusCode.OK, reviewed.StatusCode);
        await f.WithDb(async db => Assert.Equal(expired ? originalStart : newStart, (await db.Activities.SingleAsync()).StartTimeUtc));
    }

    [Fact]
    public async Task RecapOpensOnCompletionAndMembersOnlyReadTheirOwnFeedback()
    {
        await using var f = await Fixture.Create();
        var (_, id) = await f.Approved();
        using var manager = f.Client(200);
        using var member = f.Client(100);
        using var outsider = f.Client(101);
        var path = $"/api/activities/{id}/recap";
        Assert.Equal(HttpStatusCode.Conflict, (await Send(member, HttpMethod.Put, $"{path}/my-feedback",
            new { strengths = "Too early" }, "recap-too-early")).StatusCode);
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.SingleAsync();
            activity.Status = ActivityStatuses.Completed;
            activity.PublicationStatus = "COMPLETED";
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(path)).StatusCode);
        const string richFeedback = "clubhub-rich-text:v1\n[{\"tag\":\"p\",\"children\":[{\"tag\":\"strong\",\"children\":[\"Good facilitation\"]}]}]";
        var saved = await Send(member, HttpMethod.Put, $"{path}/my-feedback",
            new { strengths = richFeedback }, "member-recap");
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var version = (await Json(saved)).GetProperty("version").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Put, $"{path}/my-feedback",
            new { weaknesses = "Manager-only example" }, "manager-recap")).StatusCode);
        var own = await member.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(richFeedback, own.GetProperty("myFeedback").GetProperty("strengths").GetString());
        Assert.Empty(own.GetProperty("items").EnumerateArray());
        Assert.DoesNotContain("Manager-only example", own.GetRawText());
        Assert.Equal(2, (await manager.GetFromJsonAsync<JsonElement>(path)).GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, (await Send(member, HttpMethod.Put, $"{path}/my-feedback",
            new { expectedVersion = version, suggestions = "Add a break" }, "member-recap-edit")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(member, HttpMethod.Put, $"{path}/my-feedback",
            new { expectedVersion = version, suggestions = "Stale edit" }, "member-recap-stale")).StatusCode);
    }

    [Fact]
    public async Task PublicRegistrationDoesNotGrantAccessToInternalRecap()
    {
        await using var f = await Fixture.Create();
        var (_, id) = await f.Approved();
        using var member = f.Client(100);
        using var outsider = f.Client(101);
        var path = $"/api/activities/{id}/recap";
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.SingleAsync();
            activity.Status = ActivityStatuses.Completed;
            activity.PublicationStatus = "COMPLETED";
            activity.IsInternal = false;
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(member, HttpMethod.Put, $"{path}/my-feedback",
            new { strengths = "Member-only feedback" }, "member-feedback")).StatusCode);
        await f.WithDb(async db =>
        {
            db.ActivityParticipants.Add(new ActivityParticipant { ActivityId = id, UserId = 101, FullName = "Student 101" });
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(outsider, HttpMethod.Put, $"{path}/my-feedback",
            new { strengths = "Registered participant feedback" }, "participant-feedback")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(path)).StatusCode);
        await f.WithDb(async db =>
        {
            var registration = await db.ActivityParticipants.SingleAsync(x => x.UserId == 101);
            registration.CancelledAtUtc = Instant;
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task ClosingReportQueuePrioritizesPendingReportsAndRespectsCampusAndSemester()
    {
        await using var f = await Fixture.Create(bookingDates: true);
        using var reviewer = f.Client(202);
        using var otherCampus = f.Client(203);
        using var manager = f.Client(200);
        using var admin = f.Client(204, AuthRoles.Admin);
        await f.WithDb(async db =>
        {
            var activities = new[]
            {
                new ClubActivity { Id = 11, ClubId = 1, Title = "Approved", SemesterId = "FA2026", Status = ActivityStatuses.Completed },
                new ClubActivity { Id = 12, ClubId = 1, Title = "Older submission", SemesterId = "FA2026", Status = ActivityStatuses.Completed },
                new ClubActivity { Id = 13, ClubId = 1, Title = "Latest submission", SemesterId = "FA2026", Status = ActivityStatuses.Completed },
                new ClubActivity { Id = 14, ClubId = 2, Title = "HCM recap", SemesterId = "FA2026", Status = ActivityStatuses.Completed },
                new ClubActivity { Id = 15, ClubId = 1, Title = "Other semester", SemesterId = "SP2026", Status = ActivityStatuses.Completed },
                new ClubActivity { Id = 16, ClubId = 0, Title = "Campus activity", SemesterId = "FA2026", Status = ActivityStatuses.Completed },
                new ClubActivity { Id = 17, ClubId = 1, Title = "No recap", SemesterId = "FA2026", Status = ActivityStatuses.Completed },
            };
            db.Activities.AddRange(activities);
            for (var id = 11; id <= 16; id++)
                db.Add(new ActivityClosingReport
                {
                    ActivityId = id, Status = id == 11 ? "APPROVED" : "SUBMITTED",
                    SubmittedAtUtc = id == 11 ? Instant.AddHours(1) : Instant.AddMinutes(id),
                    SubmittedBy = 200, Version = Guid.NewGuid()
                });
            await db.SaveChangesAsync();
        });

        const string path = "/api/activities/closing-reports?semesterId=FA2026";
        using var pending = await reviewer.GetAsync(path + "&page=1&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
        var first = await Json(pending);
        Assert.Equal(3, first.GetProperty("totalItems").GetInt32());
        Assert.Equal(2, first.GetProperty("totalPages").GetInt32());
        var rows = first.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(new[] { 13, 12 }, rows.Select(row => row.GetProperty("activityId").GetInt32()));
        Assert.Equal("Latest submission", rows[0].GetProperty("title").GetString());
        Assert.Equal("Club One", rows[0].GetProperty("clubName").GetString());
        Assert.Equal("SUBMITTED", rows[0].GetProperty("status").GetString());

        var second = await Json(await reviewer.GetAsync(path + "&page=2&pageSize=2"));
        Assert.Equal("APPROVED", second.GetProperty("items")[0].GetProperty("status").GetString());
        var other = await Json(await otherCampus.GetAsync(path));
        Assert.Equal(1, other.GetProperty("totalItems").GetInt32());
        Assert.Equal(14, other.GetProperty("items")[0].GetProperty("activityId").GetInt32());
        Assert.Equal(4, (await Json(await admin.GetAsync(path))).GetProperty("totalItems").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await reviewer.GetAsync(path + "&pageSize=101")).StatusCode);

        // An inactive club remains reviewable for completed activities within the campus.
        f.ClubActive = false;
        Assert.Equal(3, (await Json(await reviewer.GetAsync(path))).GetProperty("totalItems").GetInt32());
    }

    [Fact]
    public async Task ClosingReportUsesTheCampusPolicyAndLocksRecapWhileWithReviewer()
    {
        await using var f = await Fixture.Create();
        var (_, id) = await f.Approved();
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        using var member = f.Client(100);
        const string policyPath = "/api/activities/closing-policy/1";
        var reportPath = $"/api/activities/{id}/closing-report";
        var recapPath = $"/api/activities/{id}/recap";
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync(policyPath)).StatusCode);
        var policy = await Send(reviewer, HttpMethod.Put, policyPath, new { reportDays = 4, expectedVersion = 0 }, "set-report-days");
        Assert.Equal(HttpStatusCode.OK, policy.StatusCode);
        var policyVersion = (await Json(policy)).GetProperty("version").GetInt64();
        f.Clock.Utc = new DateTimeOffset(2026, 11, 10, 14, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.SingleAsync();
            activity.Status = ActivityStatuses.Completed;
            activity.PublicationStatus = "COMPLETED";
            activity.UpdatedAtUtc = f.Clock.Utc;
            await db.SaveChangesAsync();
        });
        var expectedDeadline = new DateTimeOffset(2026, 11, 15, 0, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();
        f.Clock.Utc = f.Clock.Utc.AddDays(1);
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Put, policyPath,
            new { reportDays = 1, expectedVersion = policyVersion }, "change-report-days")).StatusCode);
        var state = await manager.GetFromJsonAsync<JsonElement>(reportPath);
        Assert.Equal(expectedDeadline, state.GetProperty("deadlineUtc").GetDateTimeOffset());
        Assert.Equal(HttpStatusCode.OK, (await Send(member, HttpMethod.Put, $"{recapPath}/my-feedback",
            new { strengths = "A useful workshop" }, "recap-before-approval")).StatusCode);
        const string richSummary = "clubhub-rich-text:v1\n[{\"tag\":\"ul\",\"children\":[{\"tag\":\"li\",\"children\":[\"Workshop completed\"]}]}]";
        var submitted = await Send(manager, HttpMethod.Post, reportPath, new { summary = richSummary }, "submit-closing-report");
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var review = await reviewer.GetFromJsonAsync<JsonElement>(reportPath);
        Assert.Equal(richSummary, review.GetProperty("report").GetProperty("summary").GetString());
        var version = (await Json(submitted)).GetProperty("version").GetGuid();
        var locked = await member.GetFromJsonAsync<JsonElement>(recapPath);
        Assert.False(locked.GetProperty("canSubmit").GetBoolean());
        Assert.Equal("SUBMITTED", locked.GetProperty("closingReportStatus").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await reviewer.GetAsync(recapPath)).StatusCode);
        var feedbackVersion = locked.GetProperty("myFeedback").GetProperty("version").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await Send(member, HttpMethod.Put, $"{recapPath}/my-feedback",
            new { expectedVersion = feedbackVersion, strengths = "Cannot edit during review" }, "recap-during-review")).StatusCode);
        var returned = await Send(reviewer, HttpMethod.Post, $"{reportPath}/return",
            new { expectedVersion = version, note = "Add one result" }, "return-closing-report");
        Assert.Equal(HttpStatusCode.OK, returned.StatusCode);
        var returnedVersion = (await Json(returned)).GetProperty("version").GetGuid();
        Assert.True((await member.GetFromJsonAsync<JsonElement>(recapPath)).GetProperty("canSubmit").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Send(member, HttpMethod.Put, $"{recapPath}/my-feedback",
            new { expectedVersion = feedbackVersion, strengths = "Updated after return" }, "recap-after-return")).StatusCode);
        var resubmitted = await Send(manager, HttpMethod.Post, reportPath,
            new { expectedVersion = returnedVersion, summary = "Updated workshop results" }, "resubmit-closing-report");
        Assert.Equal(HttpStatusCode.OK, resubmitted.StatusCode);
        version = (await Json(resubmitted)).GetProperty("version").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Send(reviewer, HttpMethod.Post, $"{reportPath}/approve",
            new { expectedVersion = version }, "approve-closing-report")).StatusCode);
        Assert.False((await member.GetFromJsonAsync<JsonElement>(recapPath)).GetProperty("canSubmit").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(member, HttpMethod.Put, $"{recapPath}/my-feedback",
            new { strengths = "Too late" }, "recap-after-approval")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(reviewer, HttpMethod.Post, $"{reportPath}/approve",
            new { expectedVersion = version }, "approve-again")).StatusCode);
    }

    [Fact]
    public async Task FinalRoleRequiresVerificationAndRemainsLockedAfterTheReportDeadline()
    {
        await using var f = await Fixture.Create();
        var (_, id) = await f.Approved();
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        var path = $"/api/activities/{id}/final-roles";
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.SingleAsync();
            activity.Status = ActivityStatuses.Completed;
            activity.UpdatedAtUtc = Instant;
            db.ActivityParticipants.Add(new ActivityParticipant { ActivityId = id, UserId = 100, FullName = "Student 100" });
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Put, $"{path}/100",
            new { role = "PARTICIPANT" }, "unverified-role")).StatusCode);
        await f.WithDb(async db =>
        {
            db.ActivityAttendances.Add(new ActivityAttendance
            {
                ActivityId = id,
                UserId = 100,
                FullName = "Student 100",
                VerificationStatus = "VERIFIED",
                AttendanceDate = DateOnly.FromDateTime(Instant.Date)
            });
            await db.SaveChangesAsync();
        });
        var candidates = await manager.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("PARTICIPANT", candidates.GetProperty("items")[0].GetProperty("eligibleRoles")[0].GetString());
        var confirmed = await Send(manager, HttpMethod.Put, $"{path}/100", new { role = "PARTICIPANT" }, "verified-role");
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var roleVersion = (await Json(confirmed)).GetProperty("version").GetGuid();
        f.Clock.Utc = new DateTimeOffset(2026, 10, 26, 0, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();
        var locked = await reviewer.GetFromJsonAsync<JsonElement>(path);
        Assert.True(locked.GetProperty("locked").GetBoolean());
        Assert.Equal("PARTICIPANT", locked.GetProperty("items")[0].GetProperty("role").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Put, $"{path}/100",
            new { role = "PARTICIPANT", expectedVersion = roleVersion }, "late-role")).StatusCode);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public async Task ClosingReportApprovalDependsOnSubmissionTimeEvenWhenReviewedAfterDeadline(int secondsFromDeadline, bool canApprove)
    {
        await using var f = await Fixture.Create();
        var (_, id) = await f.Approved();
        using var manager = f.Client(200);
        using var reviewer = f.Client(202);
        var path = $"/api/activities/{id}/closing-report";
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.SingleAsync();
            activity.Status = ActivityStatuses.Completed;
            activity.UpdatedAtUtc = Instant;
            await db.SaveChangesAsync();
        });
        var state = await manager.GetFromJsonAsync<JsonElement>(path);
        var deadline = state.GetProperty("deadlineUtc").GetDateTimeOffset();
        f.Clock.Utc = deadline.AddSeconds(secondsFromDeadline);
        var submission = await Send(manager, HttpMethod.Post, path, new { summary = "Workshop completed" }, "deadline-submission");
        Assert.Equal(HttpStatusCode.OK, submission.StatusCode);
        var version = (await Json(submission)).GetProperty("version").GetGuid();
        f.Clock.Utc = deadline.AddHours(1);
        var reviewState = await reviewer.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(canApprove, reviewState.GetProperty("canApprove").GetBoolean());
        Assert.Equal(!canApprove, reviewState.GetProperty("isOverdue").GetBoolean());
        var approval = await Send(reviewer, HttpMethod.Post, $"{path}/approve",
            new { expectedVersion = version }, "deadline-approval");
        Assert.Equal(canApprove ? HttpStatusCode.OK : HttpStatusCode.Conflict, approval.StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Application_HistoryAndExecutionAuditAreAppendOnlyForEverySaveOverload(int mode)
    {
        await using var f = await Fixture.Create(); await f.Approved();
        await f.WithDb(async db =>
        {
            var history = await db.Set<ActivityApplicationHistory>().FirstAsync(); history.ContentJson = "{}";
            async Task Save()
            {
                if (mode == 0) db.SaveChanges();
                else if (mode == 1) db.SaveChanges(false);
                else if (mode == 2) await db.SaveChangesAsync();
                else await db.SaveChangesAsync(false);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(Save);
            db.ChangeTracker.Clear(); var audit = await db.Set<ActivityExecutionAudit>().FirstAsync(); db.Remove(audit);
            await Assert.ThrowsAsync<InvalidOperationException>(Save);
        });
    }

    [Fact]
    public async Task Staffing_SqlServerUpgradePreservesLegacyRowsAndConcurrentLastSeatCreatesOneAssignment()
    {
        await using var f = await Fixture.Create(sql: true, upgrade: true); var (_, activity) = await f.Approved();
        using var manager = f.Client(200); using var one = f.Client(100); using var two = f.Client(101);
        var staffing = await Json(await manager.GetAsync($"/api/activities/{activity}/staffing"));
        var rule = staffing.GetProperty("actions")[0].GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, $"/api/activities/{activity}/publication", new { isPublished = true, expectedVersion = 1 }, "publish")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"/api/activities/{activity}/recruitment", new
        {
            expectedVersion = 2,
            title = "Last seat",
            visibility = "PUBLIC",
            eligibility = "SCHOOL_STUDENTS",
            positions = new[] { new { actionRuleId = rule, capacity = 1, assignmentKind = "STAFF" } }
        }, "recruit")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, $"/api/activities/{activity}/recruitment/status", new { expectedVersion = 3, status = "OPEN" }, "open")).StatusCode);
        staffing = await Json(await one.GetAsync($"/api/activities/{activity}/staffing"));
        var position = staffing.GetProperty("recruitment").GetProperty("positions")[0].GetProperty("id").GetGuid();
        var url = $"/api/activities/{activity}/recruitment/positions/{position}/join";
        var first = await Send(one, HttpMethod.Post, url, new { expectedVersion = 4 }, "one");
        var second = await Send(two, HttpMethod.Post, url, new { expectedVersion = 5 }, "two");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode); Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var firstId = (await Json(first)).GetProperty("id").GetGuid(); var secondId = (await Json(second)).GetProperty("id").GetGuid();
        await f.WithDb(async db => Assert.Empty(await db.Set<ActivityStaffAssignment>().ToArrayAsync()));
        var results = await Task.WhenAll(Send(manager, HttpMethod.Post, $"/api/activities/{activity}/recruitment/applications/{firstId}/review", new { expectedVersion = 6, applicationVersion = 1, decision = "APPROVED" }, "approve-one"),
            Send(manager, HttpMethod.Post, $"/api/activities/{activity}/recruitment/applications/{secondId}/review", new { expectedVersion = 6, applicationVersion = 1, decision = "APPROVED" }, "approve-two"));
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.Conflict);
        var list = await one.GetAsync("/api/clubs/1/activity-recruitments?from=2026-10-22T00:00:00Z&to=2026-10-30T00:00:00Z");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode); Assert.Single((await Json(list)).GetProperty("items").EnumerateArray());
        await f.WithDb(async db =>
        {
            Assert.Equal(2, await db.Activities.CountAsync()); Assert.Equal("Legacy row", (await db.Activities.SingleAsync(x => x.Title == "Legacy row")).Title);
            Assert.Equal(1, await db.Set<ActivityStaffAssignment>().CountAsync(x => x.ActivityId == activity));
            Assert.Equal(2, await db.Set<ActivityRecruitmentApplication>().CountAsync());
            Assert.Single(await db.Set<ActivityExecutionAudit>().Where(x => x.Action == "RECRUITMENT_REVIEWED").ToArrayAsync());
            Assert.False(db.Database.HasPendingModelChanges());
        });
    }

    [Fact]
    public async Task Recruitment_HostReviewsCurrentEligibleApplicantButStaffAndVerificationGrantCannotReview()
    {
        await using var f = await Fixture.Create(); var (_, activity) = await f.Approved();
        using var manager = f.Client(200); using var host = f.Client(100); using var applicant = f.Client(101); using var verifier = f.Client(300);
        var staffing = await Json(await manager.GetAsync($"/api/activities/{activity}/staffing"));
        var rule = staffing.GetProperty("actions")[0].GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, $"/api/activities/{activity}/publication", new { isPublished = true, expectedVersion = 1 }, "publish")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"/api/activities/{activity}/recruitment", new
        { expectedVersion = 2, title = "Staff", visibility = "PUBLIC", eligibility = "SCHOOL_STUDENTS", positions = new[] { new { actionRuleId = rule, capacity = 1, assignmentKind = "STAFF" } } }, "recruit")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Patch, $"/api/activities/{activity}/recruitment/status", new { expectedVersion = 3, status = "OPEN" }, "open")).StatusCode);
        var assigned = await Send(manager, HttpMethod.Post, $"/api/activities/{activity}/assignments", new { expectedVersion = 4, userId = 100, actionRuleId = rule, assignmentKind = "HOST" }, "host");
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        staffing = await Json(await applicant.GetAsync($"/api/activities/{activity}/staffing"));
        var position = staffing.GetProperty("recruitment").GetProperty("positions")[0].GetProperty("id").GetGuid();
        var applied = await Send(applicant, HttpMethod.Post, $"/api/activities/{activity}/recruitment/positions/{position}/join", new { expectedVersion = 5 }, "apply");
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        var application = (await Json(applied)).GetProperty("id").GetGuid();
        var review = $"/api/activities/{activity}/recruitment/applications/{application}/review";
        var decision = new { expectedVersion = 6, applicationVersion = 1, decision = "APPROVED" };
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(verifier, HttpMethod.Post, review, decision, "not-event-reviewer")).StatusCode);
        f.ApplicantEligible = false;
        Assert.Equal(HttpStatusCode.Conflict, (await Send(host, HttpMethod.Post, review, decision, "locked-account")).StatusCode);
        await f.WithDb(async db => Assert.Equal("PENDING", (await db.Set<ActivityRecruitmentApplication>().SingleAsync()).Status));
        f.ApplicantEligible = true;
        Assert.Equal(HttpStatusCode.OK, (await Send(host, HttpMethod.Post, review, decision, "host-review")).StatusCode);
        var hostId = (await Json(assigned)).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await Send(manager, HttpMethod.Post, $"/api/activities/{activity}/assignments/{hostId}/cancel", new { expectedVersion = 7 }, "remove-host")).StatusCode);
        f.IncludeManagerInStaffingRoster = true;
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"/api/activities/{activity}/assignments/{hostId}/replace",
            new { expectedVersion = 7, userId = 200, actionRuleId = rule, assignmentKind = "HOST" }, "replace-host")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(host, HttpMethod.Post, review, decision, "host-review")).StatusCode);
    }

    private sealed class Fixture(SqliteConnection? connection, WebApplication app, string? sqlConnection) : IAsyncDisposable
    {
        internal bool ManagerEnabled { get; set; } = true;
        internal bool VerifierEnabled { get; set; } = true;
        internal bool AuthorityAvailable { get; set; } = true;
        internal bool SemesterActive { get; set; } = true;
        internal bool AttendanceVerification { get; set; } = true;
        internal bool ApplicantEligible { get; set; } = true;
        internal bool IncludeManagerInStaffingRoster { get; set; }
        internal bool ClubActive { get; set; } = true;
        internal Func<ReserveRawFundingRequest, RawFundingReceipt>? FundingReceipt { get; set; }
        internal ClubPauseProof? PauseProof { get; set; }
        internal TestClock Clock { get; } = new();
        internal static async Task<Fixture> Create(bool sql = false, bool upgrade = false, string clubCampus = "HN", bool bookingDates = false)
        {
            var connection = sql ? null : new SqliteConnection("Data Source=:memory:");
            if (connection is not null) await connection.OpenAsync();
            var sqlConnection = sql ? new SqlConnectionStringBuilder(
                Environment.GetEnvironmentVariable("ADMIN_SERVICE_TEST_CONNECTION_STRING")
                ?? "Server=(localdb)\\ClubManagerApiTests;Integrated Security=True;TrustServerCertificate=True")
            {
                InitialCatalog = "ClubHub_ActionTests_" + Guid.NewGuid().ToString("N"),
            }.ConnectionString : null;
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Issuer"] = "ClubReportHub",
                ["Jwt:Audience"] = "ClubReportHub.Client",
                ["Jwt:SigningKey"] = SigningKey,
                ["Security:InternalWorkflowToken"] = "test-internal-token"
            });
            Fixture f = null!;
            var handler = new Handler(async r =>
            {
                if (!f.AuthorityAvailable) return new(HttpStatusCode.ServiceUnavailable);
                var path = r.RequestUri!.AbsolutePath;
                var actor = r.Headers.Authorization?.Parameter is { } token ? int.Parse(new JwtSecurityTokenHandler().ReadJwtToken(token).Subject) : 0;
                object? result = null;
                if (path.EndsWith("/user-profiles", StringComparison.Ordinal))
                {
                    var ids = (await r.Content!.ReadFromJsonAsync<int[]>())!;
                    result = ids.Select(id => new InternalUserProfile(id, "User " + id, id + "@example.test", id == 203 ? "HCM" : clubCampus, id != 101 || f.ApplicantEligible, false, null)).ToArray();
                }
                else if (path == "/api/internal/experience/student/club-scope")
                    result = new StudentClubScope([], Instant, "fixture");
                else if (path == "/api/internal/experience/clubs/1/manager-ids")
                    result = new[] { 200 };
                else if (path == "/api/internal/experience/clubs/1/members-at")
                {
                    var membership = await r.Content!.ReadFromJsonAsync<ClubMembersAtRequest>();
                    Assert.Equal(Instant.AddDays(1), membership!.AtUtc);
                    result = new[] { 100 };
                }
                else if (path.Contains("/pauses/", StringComparison.Ordinal)) result = f.PauseProof;
                else if (path.StartsWith("/api/internal/experience/clubs/", StringComparison.Ordinal))
                {
                    var clubId = int.Parse(path.Split('/').Last());
                    _ = int.TryParse(r.RequestUri.Query.Split('=').Last(), out var subject);
                    result = clubId switch
                    {
                        1 => new ClubExperienceAuthority(1, "Club One", clubCampus, f.ClubActive, subject is 100 or 200, Instant.AddDays(-10)),
                        2 => new ClubExperienceAuthority(2, "Club Two", "HCM", true, false, null),
                        _ => null
                    };
                }
                else if (path == "/api/clubs/me/access")
                    result = actor == 200 && f.ManagerEnabled ? new[] { new ClubAccessSnapshot(1, "Club One", true, false, true, [200], [100, 200]) } : Array.Empty<ClubAccessSnapshot>();
                else if (path.StartsWith("/api/internal/experience/semesters/FA2026", StringComparison.Ordinal))
                    result = new SemesterReference(Guid.Parse("11111111-1111-1111-1111-111111111111"), "FA2026", Instant.AddDays(-30), Instant.AddDays(60), f.SemesterActive);
                else if (path == "/api/v1/semesters/FA2026/approved-experience-policies")
                    result = new { items = new[] { new { policyVersion = CampusPolicyVersion } } };
                else if (path == $"/api/internal/experience/policies/{CampusPolicyVersion}")
                    result = new ExperiencePolicyReference(CampusPolicyVersion, "V1", "FA2026", Instant.AddDays(-30),
                        Instant.AddDays(60), "APPROVED", "PROJECT", 2, "REVERSE_SOURCE_INVALIDATION");
                else if (path == "/api/internal/experience/raw-funding/reserve" && f.FundingReceipt is { } reserve)
                    result = reserve((await r.Content!.ReadFromJsonAsync<ReserveRawFundingRequest>())!);
                else if (path == "/api/internal/experience/capabilities")
                    result = new VerificationCapabilityResponse(actor == 300 && f.VerifierEnabled && (!r.RequestUri.Query.Contains("attendance.verify", StringComparison.Ordinal) || f.AttendanceVerification));
                else if (path == "/api/clubs/1/roles" && r.RequestUri.Query.Contains("includeStaffing=true", StringComparison.Ordinal))
                    result = new
                    {
                        version = Guid.NewGuid(),
                        page = 1,
                        totalItems = 2,
                        totalPages = 1,
                        items = new[]
                    {
                        new ClubAssignmentCandidate(91, 901, "Event member", Instant.AddDays(-2)) { StaffingKind = "HOST" },
                        new ClubAssignmentCandidate(92, 902, "Regular member", Instant.AddDays(-2)) { StaffingKind = "STAFF" }
                    }
                    };
                else if (path.EndsWith("/member-roster/resolve", StringComparison.Ordinal))
                {
                    var roster = new List<ClubMemberRosterItem> { new(1, 100, "User 100", "100@example.test", "", "Member", "Approved", Instant.AddDays(-10)) };
                    if (f.IncludeManagerInStaffingRoster)
                        roster.Add(new(2, 200, "User 200", "200@example.test", "", "Member", "Approved", Instant.AddDays(-10)));
                    result = roster;
                }
                else if (path.EndsWith("/member-roster", StringComparison.Ordinal))
                    result = new ClubMemberRosterPage([new ClubMemberRosterItem(1, 100, "User 100", "100@example.test", "", "Member", "Approved", Instant.AddDays(-10))], 1, 100, 1, 1);
                return result is null ? new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
            });
            HttpClient Http() => new(handler, false) { BaseAddress = new Uri("http://authority/") };
            builder.Services.AddDbContext<ActivityDbContext>(options =>
            {
                if (sqlConnection is not null)
                {
                    options.UseSqlServer(sqlConnection);
                    return;
                }
                options.UseSqlite(connection!);
                if (bookingDates)
                    options.ReplaceService<IModelCustomizer, BookingSqliteModelCustomizer>();
            });
            builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);
            builder.Services.AddSingleton(new ClubAccessClient(Http(), new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 }), NullLogger<ClubAccessClient>.Instance));
            builder.Services.AddSingleton(new CurrentUserProfileClient(Http(), builder.Configuration));
            builder.Services.AddSingleton(new ClubExperienceAuthorityClient(Http(), builder.Configuration));
            builder.Services.AddSingleton(new SemesterCatalogClient(Http(), builder.Configuration));
            builder.Services.AddSingleton(new ExperienceAuthorityClient(Http(), builder.Configuration));
            builder.Services.AddSingleton(new ActivityService.Services.RawFundingClient(Http(), builder.Configuration));
            builder.Services.AddSingleton(new ClubMemberRosterClient(Http()));
            builder.Services.AddSingleton(new ReportVerificationClient(Http(), NullLogger<ReportVerificationClient>.Instance));
            builder.Services.AddSingleton<TimeProvider>(_ => f.Clock);
            var app = builder.Build(); f = new(connection, app, sqlConnection);
            app.UseAuthentication(); app.UseAuthorization(); app.MapActivityEndpoints(); app.MapActivityApplicationEndpoints(); app.MapActivityStaffingEndpoints(); app.MapActivityContestEndpoints();
            app.MapActivityBookingEndpoints();
            app.MapStudentActivityEndpoints();
            try
            {
                await f.WithDb(async db =>
                {
                    if (!sql) { await db.Database.EnsureCreatedAsync(); return; }
                    if (upgrade)
                    {
                        await db.GetService<IMigrator>().MigrateAsync("20261013142006_StudentActivityDiscovery");
                        // Seed only columns that existed at the historical migration boundary.
                        await db.Database.ExecuteSqlInterpolatedAsync($"""
                            INSERT INTO Activities
                                (ClubId, ClubName, Title, Description, Location, StartTimeUtc, EndTimeUtc,
                                 MeetingDaysCsv, Status, CreatedByUserId, CreatedAtUtc, UpdatedAtUtc)
                            VALUES (1, N'Legacy', N'Legacy row', N'Preserved', N'Hall',
                                {Instant.AddDays(-2)}, {Instant.AddDays(-1)}, N'', {ActivityStatuses.Scheduled},
                                200, {Instant}, {Instant})
                            """);
                    }
                    await db.Database.MigrateAsync();
                    if (upgrade) Assert.True((await db.Activities.SingleAsync()).IsInternal);
                });
            }
            catch { await f.DisposeAsync(); throw; }
            await app.StartAsync(); return f;
        }
        internal HttpClient Client(int actor, string? role = null)
        {
            role ??= actor is 200 or 201 ? AuthRoles.ClubManager : actor is 202 or 203 ? AuthRoles.StudentAffairsAdmin : AuthRoles.ClubMember;
            var token = new JwtSecurityToken("ClubReportHub", "ClubReportHub.Client",
                [new Claim(JwtRegisteredClaimNames.Sub, actor.ToString()), new Claim(ClaimTypes.Role, role)],
                DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(30),
                new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256));
            var client = app.GetTestClient(); client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token)); return client;
        }
        internal async Task<(int Id, int ActivityId)> Approved(string method = "WORK_REVIEW", bool? isContest = null)
        {
            using var manager = Client(200); using var reviewer = Client(202);
            var created = await Send(manager, HttpMethod.Post, "/api/activity-applications", Payload(method: method, isContest: isContest), isContest == true ? "create-contest" : "create");
            Assert.Equal(HttpStatusCode.Created, created.StatusCode); var id = (await Json(created)).GetProperty("id").GetInt32();
            Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Post, $"/api/activity-applications/{id}/submit", new { expectedVersion = 1 }, "submit")).StatusCode);
            var approved = await Send(reviewer, HttpMethod.Post, $"/api/activity-applications/{id}/review", new { expectedVersion = 2, decision = "APPROVED", reason = "Approved without points" }, "approve");
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
            var activityId = (await Json(approved)).GetProperty("activityId").GetInt32();
            // Execution tests provide their own assignments, starting from empty capacity.
            await WithDb(db => db.Set<ActivityStaffAssignment>().Where(row => row.ActivityId == activityId).ExecuteDeleteAsync());
            return (id, activityId);
        }
        internal async Task WithDb(Func<ActivityDbContext, Task> action)
        { await using var scope = app.Services.CreateAsyncScope(); await action(scope.ServiceProvider.GetRequiredService<ActivityDbContext>()); }
        internal async Task Pause(ClubPausedEvent message)
        {
            await using var scope = app.Services.CreateAsyncScope();
            await new ActivityService.Services.ActivityExperienceEventHandler(scope.ServiceProvider.GetRequiredService<ActivityDbContext>(),
                scope.ServiceProvider.GetRequiredService<CurrentUserProfileClient>(), scope.ServiceProvider.GetRequiredService<ClubExperienceAuthorityClient>())
                .ProcessAsync(message.EventId, ExperienceRoutingKeys.ClubPaused, JsonSerializer.SerializeToElement(message), default);
        }
        public async ValueTask DisposeAsync()
        {
            if (sqlConnection is not null)
            {
                var identity = new SqlConnectionStringBuilder(sqlConnection);
                if (!identity.InitialCatalog.StartsWith("ClubHub_ActionTests_", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected test database.");
                await WithDb(async db => await db.Database.EnsureDeletedAsync());
            }
            await app.DisposeAsync(); if (connection is not null) await connection.DisposeAsync();
        }
    }
    private sealed class TestClock : TimeProvider
    { internal DateTimeOffset Utc { get; set; } = Instant; public override DateTimeOffset GetUtcNow() => Utc; }
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request); }
}
