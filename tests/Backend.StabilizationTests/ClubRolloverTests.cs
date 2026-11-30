using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using ClubService.Data;
using ClubService.Endpoints;
using ClubService.Models;
using ClubService.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace Backend.StabilizationTests;

public sealed class ClubRolloverTests
{
    private const string Key = "ClubRollover-Only-For-Tests-Long-Jwt-Signing-Key";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    [Fact]
    public Task PreviewDoesNotMutateAndCommitEndsOnlyTwoAbsencesAndPromotesEligibleVice() => Promotion(false);
    [GovernanceSqlFact]
    public Task SqlRolloverPreservesHistoryAndFilteredUniqueOwnershipIndexes() => Promotion(true);
    private static async Task Promotion(bool sql)
    {
        await using var f = await Fixture.Create(vice: true, sql: sql); using var staff = f.Client(202); using var student = f.Client(100);
        Assert.Equal(HttpStatusCode.Forbidden, (await Write(student, "/api/clubs/1/rollovers/preview", await f.Input(), "student-preview")).StatusCode);
        var preview = await Read(await Write(staff, "/api/clubs/1/rollovers/preview", await f.Input(), "preview"));
        Assert.Equal("PROMOTE_VICE", preview.GetProperty("plan").GetProperty("leadershipAction").GetString());
        Assert.Equal(1, preview.GetProperty("plan").GetProperty("endedMemberCount").GetInt32());
        await f.Db(async db => { Assert.Equal(5, await db.ClubMemberships.CountAsync()); Assert.Equal(200, (await db.ClubManagerAssignments.SingleAsync(x => x.IsActive)).ManagerUserId); Assert.Empty(await db.Set<ClubSemesterTransition>().ToArrayAsync()); });
        var path = $"/api/clubs/1/rollovers/{preview.GetProperty("previewId").GetGuid()}/commit";
        var body = new { expectedSourceFingerprint = preview.GetProperty("plan").GetProperty("sourceFingerprint").GetString(), reason = "Confirmed semester roster transition" };
        var response = await Write(staff, path, body, "commit"); var result = await Read(response);
        Assert.Equal(await response.Content.ReadAsStringAsync(), await (await Write(staff, path, body, "commit")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await Write(staff, path, body, "repeat-target")).StatusCode);
        await f.Db(async db =>
        {
            Assert.Equal(105, (await db.ClubManagerAssignments.SingleAsync(x => x.IsActive)).ManagerUserId);
            var ended = await db.ClubMemberships.IgnoreQueryFilters().SingleAsync(x => x.UserId == 100);
            Assert.True(ended.IsDeleted); Assert.Equal(ClubMembershipStatuses.Inactive, ended.Status);
            Assert.Equal(ClubMembershipStatuses.Approved, (await db.ClubMemberships.SingleAsync(x => x.UserId == 104)).Status);
            Assert.Single(await db.MembershipActions.Where(x => x.MembershipId == ended.Id).ToArrayAsync());
            Assert.Single(await db.Set<ClubSemesterTransition>().ToArrayAsync()); Assert.Single(await db.Set<ClubGovernanceReport>().ToArrayAsync());
            Assert.Equal("SUPERSEDED", (await db.Set<ClubViceAppointment>().SingleAsync()).Status);
            Assert.True((await db.Clubs.SingleAsync()).IsActive);
            var term = await db.Set<ClubGovernanceTerm>().SingleAsync(x => x.SemesterId == f.Pair.Current.SemesterKey);
            Assert.NotEqual(Guid.Empty, term.RevisionId);
        });
        if (sql)
        {
            staff.DefaultRequestHeaders.Add("X-Internal-Workflow-Token", "rollover-test-internal");
            var historical = await staff.PostAsJsonAsync("/api/internal/experience/clubs/1/members-at", new ClubMembersAtRequest(f.Clock.Utc.AddDays(-1), [100]));
            Assert.Equal(HttpStatusCode.OK, historical.StatusCode); Assert.Contains(100, (await historical.Content.ReadFromJsonAsync<int[]>())!);
        }
        var history = await staff.GetFromJsonAsync<JsonElement>("/api/clubs/1/rollovers");
        var saved = Assert.Single(history.GetProperty("items").EnumerateArray());
        Assert.False(saved.GetProperty("plan").TryGetProperty("rosters", out _)); // No campus-wide roster leak to BOD history.
        Assert.Equal("ACTIVE", result.GetProperty("lifecycleStatus").GetString());
    }
    [Fact]
    public async Task ChangedRosterUnavailableAuthorityAndExpiredPreviewCannotApplyAnyMembershipChanges()
    {
        await using var f = await Fixture.Create(); using var staff = f.Client(202); using var foreign = f.Client(203);
        Assert.Equal(HttpStatusCode.Forbidden, (await Write(foreign, "/api/clubs/1/rollovers/preview", await f.Input(), "foreign-preview")).StatusCode);
        var preview = await Read(await Write(staff, "/api/clubs/1/rollovers/preview", await f.Input(), "preview"));
        var path = $"/api/clubs/1/rollovers/{preview.GetProperty("previewId").GetGuid()}/commit";
        var input = new { expectedSourceFingerprint = preview.GetProperty("plan").GetProperty("sourceFingerprint").GetString(), reason = "Versioned rollover proof" };
        f.Available = false;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Write(staff, path, input, "unavailable")).StatusCode);
        f.Available = true; f.Pair = f.Pair with { Current = f.Pair.Current with { Version = Guid.NewGuid() } };
        Assert.Equal(HttpStatusCode.Conflict, (await Write(staff, path, input, "changed-roster")).StatusCode);
        f.Clock.Utc = f.Clock.Utc.AddHours(2);
        Assert.Equal(HttpStatusCode.Conflict, (await Write(staff, path, input, "expired")).StatusCode);
        await f.Db(async db => { Assert.Equal(5, await db.ClubMemberships.CountAsync()); Assert.Empty(await db.Set<ClubSemesterTransition>().ToArrayAsync()); Assert.Equal(200, (await db.ClubManagerAssignments.SingleAsync(x => x.IsActive)).ManagerUserId); });
    }
    [Fact]
    public Task PausedClubCannotBypassNominationAndDeclineDoesNotReactivateWhileConsentRestoresOneOwner() => Emergency(false);
    [GovernanceSqlFact]
    public Task SqlEmergencyAcceptanceReactivatesWithOneConsentedOwner() => Emergency(true);
    private static async Task Emergency(bool sql)
    {
        await using var f = await Fixture.Create(vice: false, sql: sql); using var staff = f.Client(202); using var candidate = f.Client(106); using var next = f.Client(105);
        var preview = await Read(await Write(staff, "/api/clubs/1/rollovers/preview", await f.Input(), "preview"));
        var commit = await Read(await Write(staff, $"/api/clubs/1/rollovers/{preview.GetProperty("previewId").GetGuid()}/commit",
            new { expectedSourceFingerprint = preview.GetProperty("plan").GetProperty("sourceFingerprint").GetString(), reason = "No eligible vice; pause this club" }, "commit"));
        var pauseId = commit.GetProperty("transitionId").GetGuid();
        await f.Db(async db => { Assert.False((await db.Clubs.SingleAsync()).IsActive); Assert.Empty(await db.ClubManagerAssignments.Where(x => x.IsActive).ToArrayAsync()); Assert.Single(await db.OutboxMessages.Where(x => x.EventType == ExperienceRoutingKeys.ClubPaused).ToArrayAsync()); });
        Assert.Equal(HttpStatusCode.Conflict, (await staff.PutAsJsonAsync("/api/clubs/1", new { name = "Club One", isActive = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await staff.PostAsJsonAsync("/api/clubs/1/managers", new { managerUserId = 105, managerName = "Bypass" })).StatusCode);
        async Task<JsonElement> Offer(int id, string key)
        {
            return await Read(await Write(staff, "/api/clubs/1/emergency-nominations", new
            {
                userId = id,
                semesterId = f.Pair.Current.SemesterId,
                expectedClubVersion = await f.Version(),
                expectedRosterVersion = f.Pair.Current.Version,
                reason = "Independent emergency leadership nomination"
            }, key));
        }
        var offer = await Offer(106, "nominate-first"); var id = offer.GetProperty("nomination").GetProperty("id").GetGuid();
        var own = await candidate.GetFromJsonAsync<JsonElement>("/api/clubs/emergency-nominations/me"); Assert.Single(own.GetProperty("items").EnumerateArray());
        var decline = await Write(candidate, $"/api/clubs/1/emergency-nominations/{id}/decision", new { expectedVersion = offer.GetProperty("nomination").GetProperty("version").GetGuid(), expectedClubVersion = offer.GetProperty("clubVersion").GetGuid(), decision = "DECLINE" }, "decline");
        Assert.Equal("PAUSED", (await Read(decline)).GetProperty("lifecycleStatus").GetString());
        f.Clock.Utc = f.Clock.Utc.AddMinutes(5);
        offer = await Offer(105, "nominate-second"); id = offer.GetProperty("nomination").GetProperty("id").GetGuid();
        var version = offer.GetProperty("nomination").GetProperty("version").GetGuid(); var clubVersion = offer.GetProperty("clubVersion").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await Write(candidate, $"/api/clubs/1/emergency-nominations/{id}/decision", new { expectedVersion = version, expectedClubVersion = clubVersion, decision = "ACCEPT", acceptClubRules = true, committedToParticipate = true }, "foreign-offer")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Write(next, $"/api/clubs/1/emergency-nominations/{id}/decision", new { expectedVersion = version, expectedClubVersion = clubVersion, decision = "ACCEPT" }, "no-consent")).StatusCode);
        var acceptBody = new { expectedVersion = version, expectedClubVersion = clubVersion, decision = "ACCEPT", acceptClubRules = true, committedToParticipate = true };
        var accepted = await Read(await Write(next, $"/api/clubs/1/emergency-nominations/{id}/decision", acceptBody, "accept"));
        Assert.Equal("ACTIVE", accepted.GetProperty("lifecycleStatus").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Write(next, $"/api/clubs/1/emergency-nominations/{id}/decision", acceptBody, "accept")).StatusCode);
        await f.Db(async db =>
        {
            Assert.Equal(105, (await db.ClubManagerAssignments.SingleAsync(x => x.IsActive)).ManagerUserId); Assert.True((await db.Clubs.SingleAsync()).IsActive); Assert.Null((await db.Clubs.SingleAsync()).PausedAtUtc);
            var member = await db.ClubMemberships.SingleAsync(x => x.UserId == 105); Assert.True(member.AcceptedClubRules && member.CommittedToParticipate); Assert.NotNull(member.ConsentedAtUtc);
            Assert.Single(await db.MembershipActions.Where(x => x.MembershipId == member.Id && x.Action == "EMERGENCY_OWNER_CONSENT").ToArrayAsync());
        });
        staff.DefaultRequestHeaders.Add("X-Internal-Workflow-Token", "rollover-test-internal");
        var proof = await staff.GetFromJsonAsync<ClubPauseProof>($"/api/internal/experience/clubs/1/pauses/{pauseId}");
        Assert.NotNull(proof!.ReactivatedAtUtc); Assert.Equal(pauseId, proof.TransitionId);
    }
    private static Task<HttpResponseMessage> Write(HttpClient client, string path, object body, string key)
    { var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) }; request.Headers.Add("Idempotency-Key", key); return client.SendAsync(request); }
    private static async Task<JsonElement> Read(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return await response.Content.ReadFromJsonAsync<JsonElement>(); }

    private sealed class Fixture(SqliteConnection? connection, WebApplication app, string? sqlConnection) : IAsyncDisposable
    {
        internal bool Available = true;
        internal readonly Clock Clock = new();
        internal RolloverRosterPair Pair = null!;
        internal static async Task<Fixture> Create(bool vice = true, bool sql = false)
        {
            var sqlite = sql ? null : new SqliteConnection("Data Source=:memory:"); if (sqlite is not null) await sqlite.OpenAsync();
            var sqlConnection = sql ? new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ADMIN_SERVICE_TEST_CONNECTION_STRING")!) { InitialCatalog = "ClubHub_RolloverTests_" + Guid.NewGuid().ToString("N") }.ConnectionString : null;
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" }); builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Issuer"] = "ClubReportHub", ["Jwt:Audience"] = "ClubReportHub.Client", ["Jwt:SigningKey"] = Key, ["Security:InternalWorkflowToken"] = "rollover-test-internal" });
            builder.Services.AddDbContext<ClubDbContext>(o => { if (sqlite is not null) o.UseSqlite(sqlite); else o.UseSqlServer(sqlConnection, x => x.EnableRetryOnFailure()); }); builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);
            Fixture f = null!;
            builder.Services.AddSingleton<TimeProvider>(_ => f.Clock);
            builder.Services.AddSingleton(new CurrentUserProfileClient(new(new Handler(async request =>
            {
                var ids = await request.Content!.ReadFromJsonAsync<int[]>();
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(ids!.Select(id => new InternalUserProfile(id, "Account " + id, id + "@example.test", id == 203 ? "HCM" : "HAN", true, false, null))) };
            }))
            { BaseAddress = new("http://profiles/") }, builder.Configuration));
            builder.Services.AddSingleton(new SemesterRosterClient(new(new Handler(async request =>
            {
                if (!f.Available) return new(HttpStatusCode.ServiceUnavailable);
                if (request.RequestUri!.AbsolutePath.EndsWith("/rollover-source")) return new(HttpStatusCode.OK) { Content = JsonContent.Create(f.Pair) };
                var query = (await request.Content!.ReadFromJsonAsync<RosterLookupQuery>())!;
                var ids = f.Pair.Current.ActiveUserIds.Where(id => query.UserId is null || id == query.UserId).Where(id => !((query.ExcludedUserIds ?? []).Contains(id))).ToArray();
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new RosterLookupResult(f.Pair.Current.SemesterKey, f.Pair.Current.SemesterId, "HAN", "AVAILABLE", f.Pair.Current.Version, f.Pair.Current.RevisionId,
                    ids.Select(id => new EligibleRosterStudent(id, "Account " + id, "SE" + id, true, false, true)).ToArray(), 1, 20, ids.Length, 1))
                };
            }))
            { BaseAddress = new("http://roster/") }, builder.Configuration));
            builder.Services.AddSingleton(new WorkspaceCatalogClient(new(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(new WorkspaceCatalog([new(f.Pair.Current.SemesterKey, f.Pair.Current.SemesterId, "Current", true, true, f.Pair.Current.StartsAt, f.Pair.Current.EndsAt, f.Pair.Current.SemesterId, 2026, "FA", "AVAILABLE", "AVAILABLE")], [], "PROJECT", "AVAILABLE", f.Clock.Utc)) })))
            { BaseAddress = new("http://catalog/") }, builder.Configuration));
            var app = builder.Build(); f = new(sqlite, app, sqlConnection);
            f.Pair = new(new(Guid.NewGuid(), "SU2026", "HAN", f.Clock.Utc.AddMonths(-5), f.Clock.Utc.AddMonths(-2), false, Guid.NewGuid(), Guid.NewGuid(), "IMPORT", [104, 105, 106, 200]),
                new(Guid.NewGuid(), "FA2026", "HAN", f.Clock.Utc.AddMonths(-1), f.Clock.Utc.AddMonths(2), true, Guid.NewGuid(), Guid.NewGuid(), "IMPORT", [105, 106]));
            app.UseAuthentication(); app.UseAuthorization(); app.MapClubEndpoints(); app.MapManagerEndpoints(); app.MapClubRolloverEndpoints();
            await f.Db(async db =>
            {
                if (sqlite is null) await db.Database.MigrateAsync(); else await db.Database.EnsureCreatedAsync();
                var club = new Club { Name = "Club One", Code = "CLUB-ONE", CampusCode = "HAN" };
                db.Clubs.Add(club); await db.SaveChangesAsync();
                Assert.Equal(1, club.Id);
                db.ClubManagerAssignments.Add(new ClubManagerAssignment { ClubId = 1, ManagerUserId = 200, ManagerName = "Owner", AssignedAtUtc = f.Clock.Utc.AddMonths(-3) });
                db.ClubMemberships.AddRange(new[] { 100, 104, 105, 106, 200 }.Select(id => new ClubMembership { ClubId = 1, UserId = id, FullName = "Member " + id, Email = id + "@example.test", Status = ClubMembershipStatuses.Approved, RequestedAtUtc = f.Clock.Utc.AddMonths(-4), ReviewedAtUtc = f.Clock.Utc.AddMonths(-4) }));
                await db.SaveChangesAsync();
                if (vice) db.Add(new ClubViceAppointment { ClubId = 1, UserId = 105, MembershipId = (await db.ClubMemberships.SingleAsync(x => x.UserId == 105)).Id, Status = "APPROVED", From = f.Clock.Utc.AddMonths(-1), Until = f.Clock.Utc.AddMonths(1) });
                var term = new ClubGovernanceTerm { ClubId = 1, SemesterId = f.Pair.Previous.SemesterKey, Sequence = 1 };
                var config = new GovernanceConfiguration(term.SemesterId, "SU2026", f.Pair.Previous.StartsAt, f.Pair.Previous.EndsAt, []);
                var revision = new ClubGovernanceRevision { TermId = term.Id, Sequence = 1, At = f.Clock.Utc.AddMonths(-3), ConfigurationJson = JsonSerializer.Serialize(config, Json) };
                term.RevisionId = revision.Id; db.AddRange(term, revision); await db.SaveChangesAsync();
            });
            await app.StartAsync(); return f;
        }
        internal HttpClient Client(int id)
        {
            var token = new JwtSecurityToken("ClubReportHub", "ClubReportHub.Client", [new Claim(JwtRegisteredClaimNames.Sub, id.ToString()), new Claim(ClaimTypes.Role, id is 202 or 203 ? AuthRoles.StudentAffairsAdmin : AuthRoles.ClubMember)], DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddHours(1), new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256));
            var client = app.GetTestClient(); client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token)); return client;
        }
        internal async Task<object> Input() => new { fromSemesterId = Pair.Previous.SemesterId, toSemesterId = Pair.Current.SemesterId, expectedClubVersion = await Version() };
        internal async Task<Guid> Version() { Guid value = default; await Db(async db => value = (await db.Clubs.SingleAsync()).ConcurrencyToken); return value; }
        internal async Task Db(Func<ClubDbContext, Task> action) { await using var scope = app.Services.CreateAsyncScope(); await action(scope.ServiceProvider.GetRequiredService<ClubDbContext>()); }
        public async ValueTask DisposeAsync()
        {
            if (sqlConnection is not null) { if (!new SqlConnectionStringBuilder(sqlConnection).InitialCatalog.StartsWith("ClubHub_RolloverTests_")) throw new InvalidOperationException("Unexpected database."); await Db(async db => await db.Database.EnsureDeletedAsync()); }
            await app.DisposeAsync(); if (connection is not null) await connection.DisposeAsync();
        }
    }
    private sealed class Clock : TimeProvider { internal DateTimeOffset Utc = new(2026, 11, 28, 0, 0, 0, TimeSpan.Zero); public override DateTimeOffset GetUtcNow() => Utc; }
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handler(request); }
}
