using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Contracts;
using ActivityService.Data;
using ActivityService.Endpoints;
using ActivityService.Infrastructure;
using ActivityService.Models;
using ActivityService.Services;
using AdminService.Contracts;
using AdminService.Data;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Experience;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Backend.StabilizationTests;

public sealed partial class CrossServiceWorkflowAuthorizationTests
{
    internal static string ManagerTestToken(int user) => CreateToken(user, AuthRoles.ClubMember);
    [Fact]
    public async Task ClubManager_SessionQrChecksTimeSourceLocationAndDeduplicatesThenCancellationRevokes()
    {
        await using var app = await CreateManagerSessionAppAsync();
        using var manager = CreateAdminContractClient(app, 100, AuthRoles.ClubManager);
        using var member = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        var clock = (ManagerClock)app.Services.GetRequiredService<TimeProvider>();
        const string issuePath = "/api/activities/1/sessions/1/personal-attendance-code";
        const string resolvePath = "/api/activities/1/resolve-attendance-code";
        AttendanceLocation? location = null;
        var issued = await member.PostAsJsonAsync(issuePath, new PersonalAttendanceCodeRequest(location));
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        var payload = await issued.Content.ReadFromJsonAsync<JsonElement>();
        var qr = payload.GetProperty("challenge").GetString()!;
        Assert.Matches("^[A-Za-z0-9_-]{43}$", qr);
        Assert.Equal(clock.Current.AddMinutes(5), payload.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsJsonAsync(resolvePath, new { code = qr })).StatusCode);
        var resolved = await manager.PostAsJsonAsync(resolvePath, new { code = qr });
        Assert.Equal(1, (await resolved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetInt32());
        var body = new SessionCheckInRequest(1, qr);
        manager.DefaultRequestHeaders.Add("Idempotency-Key", "qr-checkin");
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsJsonAsync("/api/activities/1/check-in", body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await manager.PostAsJsonAsync("/api/activities/1/check-in", body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await manager.PostAsJsonAsync("/api/activities/1/check-in", body)).StatusCode);
        manager.DefaultRequestHeaders.Remove("Idempotency-Key");
        manager.DefaultRequestHeaders.Add("Idempotency-Key", "fresh-key-cannot-reuse-code");
        Assert.Equal(HttpStatusCode.Conflict, (await manager.PostAsJsonAsync("/api/activities/1/check-in", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await manager.PostAsJsonAsync(resolvePath, new { code = qr })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await member.PostAsJsonAsync(issuePath, new PersonalAttendanceCodeRequest(location))).StatusCode);
        clock.Current += TimeSpan.FromMinutes(5);
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PostAsJsonAsync(resolvePath, new { code = qr })).StatusCode);
        manager.DefaultRequestHeaders.Remove("Idempotency-Key");
        Guid sessionVersion;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
            Assert.Equal(1, await db.ActivityAttendances.CountAsync());
            var redeemed = await db.AttendanceQrCodes.SingleAsync();
            Assert.Equal(104, redeemed.ParticipantUserId);
            Assert.Equal(100, redeemed.RedeemedByUserId);
            Assert.False(await db.AttendanceQrCodes.AnyAsync(code => code.CodeHash == qr));
            Assert.Equal(1, await db.OutboxMessages.CountAsync(x => x.EventType == ExperienceRoutingKeys.AttendanceVerified));
            sessionVersion = (await db.Sessions.SingleAsync()).Version;
            Assert.Equal("PENDING", (await db.ActivityAttendances.SingleAsync()).RecognitionStatus);
        }
        manager.DefaultRequestHeaders.Add("Idempotency-Key", "cancel-session");
        Assert.Equal(HttpStatusCode.OK, (await manager.PostAsJsonAsync("/api/activities/1/sessions/1/cancel", new SessionDecisionRequest(sessionVersion, "Venue unavailable."))).StatusCode);
        manager.DefaultRequestHeaders.Remove("Idempotency-Key"); manager.DefaultRequestHeaders.Add("Idempotency-Key", "after-cancellation");
        Assert.Equal(HttpStatusCode.Conflict, (await manager.PostAsJsonAsync("/api/activities/1/check-in", body)).StatusCode);
        await using var verify = app.Services.CreateAsyncScope(); var actual = verify.ServiceProvider.GetRequiredService<ActivityDbContext>();
        Assert.Equal("REVOKED", (await actual.ActivityAttendances.SingleAsync()).VerificationStatus);
        Assert.Equal(1, await actual.OutboxMessages.CountAsync(x => x.EventType == ExperienceRoutingKeys.SourceCancelled));
    }

    [Theory]
    [InlineData("HOST")]
    [InlineData("STAFF")]
    public async Task AssignedAttendanceOperatorCanPreviewButCannotConfirmAfterRemoval(string kind)
    {
        await using var app = await CreateManagerSessionAppAsync();
        using var member = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        using var staff = CreateAdminContractClient(app, 105, AuthRoles.ClubMember);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
        var assignment = new ActivityStaffAssignment { ActivityId = 2, UserId = 105, AssignmentKind = kind };
        db.Add(assignment); await db.SaveChangesAsync();
        var personal = await member.PostAsJsonAsync("/api/activities/1/sessions/1/personal-attendance-code", new {});
        var code = (await personal.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challenge").GetString();
        const string resolve = "/api/activities/1/resolve-attendance-code";
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PostAsJsonAsync(resolve, new { code })).StatusCode);
        assignment.ActivityId = 1; await db.SaveChangesAsync();
        var preview = await staff.PostAsJsonAsync(resolve, new { code }); preview.EnsureSuccessStatusCode();
        Assert.Contains("@", (await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("participantEmail").GetString());
        Assert.Empty(await db.ActivityAttendances.ToListAsync());
        assignment.Status = "REMOVED"; await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PostAsJsonAsync("/api/activities/1/check-in", new { sessionId = 1, challenge = code })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.PostAsJsonAsync("/api/activities/1/sessions/1/self-check-in", new {})).StatusCode);
        Assert.Empty(await db.ActivityAttendances.ToListAsync());
    }

    [Fact]
    public async Task ClubManager_SharedSessionQrLetsEachEligibleStudentPreviewAndSelfCheckIn()
    {
        await using var app = await CreateManagerSessionAppAsync();
        using var manager = CreateAdminContractClient(app, 100, AuthRoles.ClubManager);
        using var member = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        const string issuePath = "/api/activities/1/sessions/1/shared-attendance-code";
        const string previewPath = "/api/activities/1/preview-shared-attendance-code";
        const string redeemPath = "/api/activities/1/redeem-shared-attendance-code";

        Assert.Equal(HttpStatusCode.Conflict, (await manager.PostAsync(issuePath, null)).StatusCode);
        await using (var setup = app.Services.CreateAsyncScope())
        {
            var database = setup.ServiceProvider.GetRequiredService<ActivityDbContext>();
            (await database.Sessions.SingleAsync()).Mode = "ONLINE";
            await database.SaveChangesAsync();
        }
        var issued = await manager.PostAsync(issuePath, null);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        var issuedBody = await issued.Content.ReadFromJsonAsync<JsonElement>();
        var code = issuedBody.GetProperty("code").GetString()!;
        Assert.Matches("^[A-Za-z0-9_-]{43}$", code);
        Assert.Equal(1, issuedBody.GetProperty("sessionId").GetInt32());

        var preview = await member.PostAsJsonAsync(previewPath, new { code });
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var previewBody = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Published activity", previewBody.GetProperty("title").GetString());
        Assert.Equal("Campus", previewBody.GetProperty("location").GetString());
        Assert.False(previewBody.GetProperty("requiresLocation").GetBoolean());
        using var outsider = CreateAdminContractClient(app, 106, AuthRoles.ClubMember);
        Assert.Equal(HttpStatusCode.Conflict, (await outsider.PostAsJsonAsync(redeemPath, new { code })).StatusCode);

        member.DefaultRequestHeaders.Add("Idempotency-Key", "shared-self-check-in");
        var body = new { code, location = new AttendanceLocation(10, 106, 10) };
        Assert.Equal(HttpStatusCode.OK, (await member.PostAsJsonAsync(redeemPath, body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.PostAsJsonAsync(redeemPath, body)).StatusCode);
        member.DefaultRequestHeaders.Remove("Idempotency-Key");
        member.DefaultRequestHeaders.Add("Idempotency-Key", "shared-retry-with-new-key");
        Assert.Equal(HttpStatusCode.Conflict, (await member.PostAsJsonAsync(redeemPath, body)).StatusCode);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
        var attendance = await db.ActivityAttendances.SingleAsync();
        Assert.Equal(104, attendance.UserId);
        Assert.Equal("SHARED_QR", attendance.VerificationMethod);
        Assert.Equal("VERIFIED", attendance.VerificationStatus);
    }

    [Fact]
    public async Task ClubManager_QrCodesForConcurrentActivitiesStayInTheirOwnActivityAndSession()
    {
        await using var app = await CreateManagerSessionAppAsync();
        using var manager = CreateAdminContractClient(app, 100, AuthRoles.ClubManager);
        using var member = CreateAdminContractClient(app, 104, AuthRoles.ClubMember);
        int activityId, sessionId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
            var activity = (ClubActivity)db.Entry(await db.Activities.SingleAsync()).CurrentValues.ToObject();
            activity.Id = 0;
            activity.Title = "Concurrent QR activity";
            db.Activities.Add(activity);
            await db.SaveChangesAsync();
            var session = (ActivitySession)db.Entry(await db.Sessions.SingleAsync()).CurrentValues.ToObject();
            session.Id = 0;
            session.ActivityId = activity.Id;
            db.Sessions.Add(session);
            db.ActivityParticipants.Add(new ActivityParticipant { ActivityId = activity.Id, UserId = 104, FullName = "Student A" });
            await db.SaveChangesAsync();
            activityId = activity.Id;
            sessionId = session.Id;
        }
        var request = new PersonalAttendanceCodeRequest(new(10, 106, 10));
        var issued = await Task.WhenAll(
            member.PostAsJsonAsync("/api/activities/1/sessions/1/personal-attendance-code", request),
            member.PostAsJsonAsync($"/api/activities/{activityId}/sessions/{sessionId}/personal-attendance-code", request));
        var first = (await issued[0].Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challenge").GetString();
        var second = (await issued[1].Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challenge").GetString();
        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PostAsJsonAsync($"/api/activities/{activityId}/resolve-attendance-code", new { code = first })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PostAsJsonAsync("/api/activities/1/resolve-attendance-code", new { code = second })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await manager.PostAsJsonAsync($"/api/activities/{activityId}/resolve-attendance-code", new { code = second })).StatusCode);
    }

    [Fact]
    public async Task ClubManager_RecurringSessionsUseVietnamDatesExclusionsAndShiftAttendanceWindows()
    {
        await using var app = await CreateManagerSessionAppAsync(); using var manager = CreateAdminContractClient(app, 100, AuthRoles.ClubManager);
        Guid version; await using (var scope = app.Services.CreateAsyncScope()) version = (await scope.ServiceProvider.GetRequiredService<ActivityDbContext>().Activities.SingleAsync()).Version;
        manager.DefaultRequestHeaders.Add("Idempotency-Key", "recurrence");
        var start = new DateTimeOffset(2026, 10, 19, 2, 0, 0, TimeSpan.Zero);
        var request = new CreateActivitySessionsRequest(version, new("ONLINE", start, start.AddMinutes(30), null, true),
            Weekdays: [1, 3], StartTime: new(9, 0), EndTime: new(10, 0), RangeStartDate: new(2026, 10, 19),
            RangeEndDate: new(2026, 11, 1), ExcludedDates: [new(2026, 10, 21)]);
        var response = await manager.PostAsJsonAsync("/api/activities/1/sessions", request); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>(); Assert.Equal(3, created.GetProperty("total").GetInt32());
        var session = created.GetProperty("items")[0]; Assert.Equal(start, session.GetProperty("startTime").GetDateTimeOffset());
        Assert.Equal(start, session.GetProperty("attendancePolicy").GetProperty("opensAt").GetDateTimeOffset());
        foreach (var occurrence in created.GetProperty("items").EnumerateArray())
        {
            var occurrenceStart = occurrence.GetProperty("startTime").GetDateTimeOffset();
            Assert.Equal(occurrenceStart, occurrence.GetProperty("attendancePolicy").GetProperty("opensAt").GetDateTimeOffset());
            Assert.Equal(occurrenceStart.AddMinutes(30), occurrence.GetProperty("attendancePolicy").GetProperty("closesAt").GetDateTimeOffset());
        }
        Assert.Equal(HttpStatusCode.OK, (await manager.PostAsJsonAsync("/api/activities/1/sessions", request)).StatusCode);
        await using var verify = app.Services.CreateAsyncScope(); Assert.Equal(4, await verify.ServiceProvider.GetRequiredService<ActivityDbContext>().Sessions.CountAsync());
    }

    [Fact]
    public async Task ClubManager_ExternalDeclarationUsesScopedReviewsPrivateEvidenceAndUnifiedLedgerRadar()
    {
        var source = ManagerSource(); await using var app = await CreateManagerExperienceAppAsync(source);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
            db.Semesters.Add(new Semester { SemesterCode = source.SemesterId, StartDate = source.Policy.StartDate, EndDate = source.Policy.EndDate });
            db.VerificationAssignments.Add(new VerificationAssignment { UserId = 100, SourceType = "EXTERNAL", StartsAt = DateTimeOffset.UtcNow.AddDays(-1), CapabilitiesJson = "[\"contribution.review\"]" });
            await db.SaveChangesAsync();
        }
        using var author = CreateAdminContractClient(app, 104, AuthRoles.ClubMember); using var manager = CreateAdminContractClient(app, 100, AuthRoles.ClubManager);
        using var unassigned = CreateAdminContractClient(app, 101, AuthRoles.ClubManager);
        author.DefaultRequestHeaders.Add("Idempotency-Key", "declaration-evidence");
        using var upload = new MultipartFormDataContent();
        var image = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jfO0AAAAASUVORK5CYII="));
        image.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png"); upload.Add(image, "file", "external-proof.png");
        var uploaded = await author.PostAsync("/api/contributions/evidence", upload);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var evidenceId = (await uploaded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("evidenceId").GetGuid();
        author.DefaultRequestHeaders.Remove("Idempotency-Key"); author.DefaultRequestHeaders.Add("Idempotency-Key", "declaration-intake");
        var input = new SubmitDeclarationRequest("Outside effort", "Academic", "Community partner", true, null, "", "Private proof", null,
            DateOnly.FromDateTime(DateTime.UtcNow), DateOnly.FromDateTime(DateTime.UtcNow), SemesterId: source.SemesterId,
            OccurredAt: DateTimeOffset.UtcNow.AddDays(-1), ProposedAttributes: ManagerAttributes(), EvidenceRefs: [evidenceId]);
        var created = await author.PostAsJsonAsync("/api/v1/declarations", input); Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var row = (await created.Content.ReadFromJsonAsync<ContributionResponse>())!;
        Assert.Equal(HttpStatusCode.Forbidden, (await unassigned.GetAsync($"/api/v1/declarations/{row.Id}")).StatusCode);
        manager.DefaultRequestHeaders.Add("Idempotency-Key", "external-review");
        var review = new ReviewDeclarationRequest("APPROVE", "Verified.", ExpectedVersion: row.Version, VerifiedAttributes: ManagerAttributes());
        var approved = await manager.PostAsJsonAsync($"/api/v1/student-affairs/declarations/{row.Id}/review", review);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Equal(78m, (await approved.Content.ReadFromJsonAsync<ContributionResponse>())!.RawPoints);
        Assert.Equal(HttpStatusCode.OK, (await manager.PostAsJsonAsync($"/api/v1/student-affairs/declarations/{row.Id}/review", review)).StatusCode);
        var ledger = await author.GetFromJsonAsync<JsonElement>($"/api/users/me/experience-ledger?semesterId={source.SemesterId}");
        Assert.Equal(2, ledger.GetProperty("total").GetInt32());
        var radar = await author.GetFromJsonAsync<StudentRadarResponse>($"/api/v1/declarations/me/radar?semester={source.SemesterId}");
        Assert.True(radar!.IsAuthoritative); Assert.Equal(78m, radar.Pillars.Sum(x => x.RawPointsSum));
    }

    internal static async Task<WebApplication> CreateManagerSessionAppAsync(string? connection = null, bool register = true,
        bool uiRoster = false, bool outside = false, bool booking = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" }); builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "ClubReportHub",
            ["Jwt:Audience"] = "ClubReportHub.Client",
            ["Jwt:SigningKey"] = SigningKey,
            ["Security:InternalWorkflowToken"] = TestInternalWorkflowToken,
            ["Attendance:SigningKey"] = "TEST-ONLY-ATTENDANCE-KEY-AT-LEAST-32-CHARS"
        });
        var name = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<ActivityDbContext>(options =>
        {
            if (connection is null)
            {
                options.UseInMemoryDatabase(name);
                if (booking) options.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning));
            }
            else options.UseSqlServer(connection, sql => { if (!booking) sql.EnableRetryOnFailure(); });
        });
        builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment); builder.Services.AddAuthorization(o => o.AddPolicy(AuthPolicies.BusinessAccess, p => p.RequireAuthenticatedUser()));
        builder.Services.AddScoped<MemberActivityStatisticsService>();
        builder.Services.AddSingleton(new ReportVerificationClient(CreateFakeHttpClient(_ => new(HttpStatusCode.NotFound)), NullLogger<ReportVerificationClient>.Instance));
        var clock = new ManagerClock(new(2026, 10, 12, 9, 0, 0, TimeSpan.Zero)); builder.Services.AddSingleton<TimeProvider>(clock);
        var campus = booking ? CampusCodes.Hanoi : "HN";
        builder.Services.AddSingleton(new CurrentUserProfileClient(CreateFakeHttpClient(_ => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new[] {
            new InternalUserProfile(100, "Manager", "manager@example.invalid", campus, true, false, null),
            new InternalUserProfile(102, "Reviewer", "reviewer@example.invalid", campus, true, false, null),
            new InternalUserProfile(104, "Student A", "student-a@example.invalid", campus, true, false, null),
            new InternalUserProfile(105, "Student B", "student-b@example.invalid", campus, true, false, null),
            new InternalUserProfile(106, "Other campus", "other@example.invalid", "HCM", true, false, null) })
        }), builder.Configuration));
        builder.Services.AddSingleton(new ClubExperienceAuthorityClient(CreateFakeHttpClient(_ => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new ClubExperienceAuthority(1, "Club 1", campus, true, !outside, clock.Current.AddMonths(-1)))
        }), builder.Configuration));
        builder.Services.AddSingleton(new ClubAccessClient(CreateFakeHttpClient(request =>
        {
            var user = int.Parse(new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(request.Headers.Authorization!.Parameter).Subject);
            var access = new ClubAccessSnapshot(1, "Club 1", user == 100, false, user is 104 or 105, [100], [104, 105], []);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { access }) };
        }), new MemoryCache(new MemoryCacheOptions()), NullLogger<ClubAccessClient>.Instance));
        if (uiRoster) builder.Services.AddSingleton(new ExperienceAuthorityClient(CreateFakeHttpClient(request =>
            new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new VerificationCapabilityResponse(
                new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(request.Headers.Authorization!.Parameter).Subject == "100"))
            }), builder.Configuration));
        builder.Services.AddSingleton(new ClubMemberRosterClient(CreateFakeHttpClient(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("member-roster/resolve", StringComparison.Ordinal) ||
                uiRoster && request.RequestUri.AbsolutePath.Contains("member-roster", StringComparison.Ordinal))
            {
                ClubMemberRosterItem[] roster = outside ? [] : [new(1, 104, "Student A", "a@example.test", "", "Member", "Approved", clock.Current.AddMonths(-1)),
                    new(2, 105, "Student B", "b@example.test", "", "Member", "Approved", clock.Current.AddMonths(-1)),
                    new(3, 100, "Manager", "manager@example.test", "", "Manager", "Approved", clock.Current.AddMonths(-1))];
                if (request.Method == HttpMethod.Post)
                {
                    var input = request.Content!.ReadFromJsonAsync<ResolveRosterRequest>().GetAwaiter().GetResult()!;
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(roster.Where(x => input.MemberIds?.Contains(x.Id) == true || input.UserIds?.Contains(x.UserId) == true).ToArray()) };
                }
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ClubMemberRosterPage(roster, 1, 20, roster.Length, 1)) };
            }
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new[] {
            new MyClubMembership(1, 1, 104, "Student A", "Approved", clock.Current.AddMonths(-1), clock.Current.AddMonths(-1)),
            new MyClubMembership(2, 1, 105, "Student B", "Approved", clock.Current.AddMonths(-1), clock.Current.AddMonths(-1)) })
            };
        })));
        var app = builder.Build(); app.UseAuthentication(); app.UseAuthorization(); app.MapActivityEndpoints();
        if (booking) app.MapActivityBookingEndpoints();
        if (uiRoster) app.MapAttendanceManagementEndpoints();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>(); if (connection is not null) await db.Database.MigrateAsync();
            var sessionStart = register ? clock.Current.AddMinutes(-5) : clock.Current.AddHours(2);
            var source = ManagerSource(); var activity = new ClubActivity
            {
                ClubId = 1,
                ClubName = "Club 1",
                Title = "Published activity",
                IsInternal = !outside,
                Description = "Real activity",
                Location = "Campus",
                StartTimeUtc = register ? clock.Current.AddDays(-1) : sessionStart,
                EndTimeUtc = clock.Current.AddDays(30),
                PublicationStatus = "PUBLISHED",
                SemesterId = source.SemesterId,
                Capacity = register ? 10 : 1,
                RegistrationOpensAt = clock.Current.AddHours(-1),
                RegistrationClosesAt = clock.Current.AddHours(1),
                ScoringSnapshotJson = JsonSerializer.Serialize(source, ExperienceJson),
                PillarWeightsJson = JsonSerializer.Serialize(ManagerAttributes().PillarWeights, ExperienceJson)
            };
            db.Activities.Add(activity); await db.SaveChangesAsync();
            db.Sessions.Add(new ActivitySession
            {
                ActivityId = activity.Id,
                SemesterId = source.SemesterId,
                StartTimeUtc = sessionStart,
                EndTimeUtc = sessionStart.AddHours(1),
                OpensAt = sessionStart,
                ClosesAt = sessionStart.AddMinutes(30),
                Latitude = 10,
                Longitude = 106,
                RadiusMeters = 100,
                ManualConfirmationEnabled = true,
                ScoringSnapshotJson = activity.ScoringSnapshotJson!
            });
            if (register) { db.ActivityParticipants.Add(new ActivityParticipant { ActivityId = activity.Id, UserId = 104, FullName = "Student A" }); activity.RegisteredCount = 1; }
            await db.SaveChangesAsync();
        }
        await app.StartAsync(); return app;
    }
    private sealed class ManagerClock(DateTimeOffset now) : TimeProvider { internal DateTimeOffset Current = now; public override DateTimeOffset GetUtcNow() => Current; }
}

public sealed partial class ClubManagerSqlIntegrityTests
{
    [ClubManagerSqlFact]
    public async Task ClubManager_SqlServerConcurrentRegistrationsCanExceedEstimateAndKeepOneReceiptPerStudent()
    {
        await using var database = await ManagerSqlDatabase.CreateAsync();
        await using var app = await CrossServiceWorkflowAuthorizationTests.CreateManagerSessionAppAsync(database.ConnectionString, false);
        using var first = app.GetTestClient(); using var second = app.GetTestClient();
        first.DefaultRequestHeaders.Authorization = new("Bearer", CrossServiceWorkflowAuthorizationTests.ManagerTestToken(104));
        second.DefaultRequestHeaders.Authorization = new("Bearer", CrossServiceWorkflowAuthorizationTests.ManagerTestToken(105));
        first.DefaultRequestHeaders.Add("Idempotency-Key", "registration-a");
        second.DefaultRequestHeaders.Add("Idempotency-Key", "registration-b");
        const string path = "/api/activities/1/participants";
        var request = new RegisterActivityParticipantRequest(null, null);
        var clients = new[] { first, second };
        var responses = await Task.WhenAll(clients.Select(client => client.PostAsJsonAsync(path, request)));
        Assert.Contains(responses, response => response.StatusCode == HttpStatusCode.OK);
        for (var i = 0; i < responses.Length; i++)
        {
            using var response = responses[i];
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict);
            using var retry = await clients[i].PostAsJsonAsync(path, request);
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        }
        await using var db = new ActivityDbContext(new DbContextOptionsBuilder<ActivityDbContext>().UseSqlServer(database.ConnectionString).Options);
        var activity = await db.Activities.SingleAsync();
        Assert.Equal(1, activity.Capacity);
        Assert.Equal(2, activity.RegisteredCount);
        Assert.Equal(new[] { 104, 105 }, await db.ActivityParticipants.OrderBy(row => row.UserId).Select(row => row.UserId).ToArrayAsync());
        Assert.Equal(new[] { 104, 105 }, await db.Set<ApiOperationReceipt>().OrderBy(row => row.ActorId).Select(row => row.ActorId).ToArrayAsync());
    }
}
