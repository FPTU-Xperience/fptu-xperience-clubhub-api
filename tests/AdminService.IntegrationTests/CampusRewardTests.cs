using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdminService.Contracts;
using AdminService.Data;
using AdminService.Services;
using ClubReportHub.Shared.Experience;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
namespace AdminService.IntegrationTests;

public sealed class CampusRewardTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed class Authority : HttpMessageHandler
    {
        public CampusActivityRewardProof Proof { get; set; } = new(901, "HAN", "FA26", "School activity", true, true, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-1), [301, 302, 303, 304], [new(301, "First", 10, 1), new(303, "Tie", 10, 1), new(304, "Third", 5, 3)]);
        public bool Unavailable { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("STUDENT-API-TEST-ONLY-INTERNAL-TOKEN", request.Headers.GetValues("X-Internal-Workflow-Token").Single());
            if (Unavailable) return new(HttpStatusCode.ServiceUnavailable);
            if (request.RequestUri!.AbsolutePath.EndsWith("/user-profiles"))
            {
                var ids = await request.Content!.ReadFromJsonAsync<int[]>(ct) ?? [];
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(ids.Select(id => new InternalUserProfile(id, $"User {id}", $"u{id}@test.invalid", id is 203 or 302 ? "HCM" : "HAN", true, id == 304, null))) };
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/source-status"))
            {
                var query = (await request.Content!.ReadFromJsonAsync<StudentSourceStatusQuery>(ct))!;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new StudentSourceStatus(query.Sources, DateTimeOffset.UtcNow)) };
            }
            Assert.Equal("/api/internal/campus-rewards/activities/901", request.RequestUri.AbsolutePath);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(Proof) };
        }
    }
    private sealed class RewardFactory(Authority authority) : AdminApiFactory
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<CurrentUserProfileClient>(sp => new(new HttpClient(authority) { BaseAddress = new Uri("https://fixture.invalid/") }, sp.GetRequiredService<IConfiguration>()));
                services.AddHttpClient("ExperienceActivity").ConfigurePrimaryHttpMessageHandler(() => authority);
            });
        }
    }
    private static RewardFactory Configure(AdminApiFactory original, Authority authority) => new(authority);
    private static HttpClient Client(WebApplicationFactory<Program> f, string role = "student-affairs") { var c = f.CreateClient(); c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", role); c.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString()); return c; }
    private static async Task<T> Db<T>(WebApplicationFactory<Program> f, Func<AdminDbContext, Task<T>> action) { await using var scope = f.Services.CreateAsyncScope(); return await action(scope.ServiceProvider.GetRequiredService<AdminDbContext>()); }
    private static async Task<Guid> Seed(WebApplicationFactory<Program> f, string condition = "ACTIVITY_ATTENDANCE", int? stock = null, string status = "PUBLISHED") => await Db(f, async db =>
    {
        var cosmetic = new ClubCosmeticDefinition { ClubId = 0, Kind = "COLOR", Label = "School palette", DefinitionJson = "{\"background\":\"#ffffff\",\"secondary\":\"#eeeeee\",\"accent\":\"#ff8800\",\"ink\":\"#000000\"}", CreatedAt = DateTimeOffset.UtcNow };
        var reward = new ClubReward { ClubId = 0, Kind = "COLOR", Label = "School gift", Status = status, GrantIdsJson = JsonSerializer.Serialize(new[] { cosmetic.Id }), CreatedAt = DateTimeOffset.UtcNow };
        db.AddRange(cosmetic, reward, new CampusReward { Id = reward.Id, CampusCode = "HAN", SemesterId = "FA26", Condition = condition, ActivityId = condition == "QUEST_COMPLETED" ? null : 901, FromRank = condition == "CONTEST_RANK" ? 1 : null, ToRank = condition == "CONTEST_RANK" ? 1 : null, Stock = stock }); await db.SaveChangesAsync(); return reward.Id;
    });
    private static async Task<int> Run(WebApplicationFactory<Program> f, Guid id) { await using var scope = f.Services.CreateAsyncScope(); return await scope.ServiceProvider.GetRequiredService<CampusRewardService>().ReconcileAsync(id, default); }
    [Fact]
    public async Task VerifiedAttendanceAwardsOnceToActiveStudentsInCampusWithoutDebit()
    {
        using var original = new AdminApiFactory(); var authority = new Authority(); using var f = Configure(original, authority); using var c = Client(f);
        var id = await Seed(f); Assert.Equal(2, await Run(f, id)); Assert.Equal(0, await Run(f, id));
        var users = await Db(f, db => db.Set<CampusRewardGrant>().OrderBy(x => x.UserId).Select(x => x.UserId).ToArrayAsync()); Assert.Equal(new[] { 301, 303 }, users);
        await Db(f, async db => { Assert.Equal(2, await db.Set<ClubCosmeticOwnership>().CountAsync()); Assert.All(await db.Set<ClubRewardRedemption>().ToArrayAsync(), r => { Assert.Equal(0, r.Amount); Assert.Equal("CAMPUS_CONDITION_V1", r.PolicyVersion); }); Assert.Empty(await db.Set<ClubCreditWallet>().ToArrayAsync()); return 0; });
    }
    [Fact]
    public async Task ContestRequiresFinalSnapshotAndAwardsAllTiedQualifyingRanks()
    {
        using var original = new AdminApiFactory(); var authority = new Authority(); using var f = Configure(original, authority); var id = await Seed(f, "CONTEST_RANK");
        var final = authority.Proof; authority.Proof = final with { FinalizedAt = null, ContestVersion = null }; Assert.Equal(0, await Run(f, id));
        authority.Proof = final; Assert.Equal(2, await Run(f, id)); Assert.Equal(0, await Run(f, id));
        var proofs = await Db(f, db => db.Set<CampusRewardGrant>().Select(x => x.ProofJson).ToArrayAsync()); Assert.All(proofs, x => Assert.Equal(1, JsonSerializer.Deserialize<JsonElement>(x).GetProperty("rank").GetInt32()));
    }
    [Theory]
    [InlineData("HCM", "FA26", true)]
    [InlineData("HAN", "SP26", true)]
    [InlineData("HAN", "FA26", false)]
    public async Task WrongCampusSemesterOrUnavailableActivityNeverAwards(string campus, string semester, bool available)
    {
        using var original = new AdminApiFactory(); var authority = new Authority(); using var f = Configure(original, authority); var id = await Seed(f);
        authority.Proof = authority.Proof with { CampusCode = campus, SemesterId = semester, Available = available }; Assert.Equal(0, await Run(f, id));
    }
    [Fact]
    public async Task StockIsRespectedAcrossWorkerRunsAndRetiredRewardsDoNotAward()
    {
        using var original = new AdminApiFactory(); using var f = Configure(original, new Authority()); var id = await Seed(f, stock: 1); Assert.Equal(1, await Run(f, id)); Assert.Equal(0, await Run(f, id));
        var retired = await Seed(f, status: "RETIRED"); Assert.Equal(0, await Run(f, retired));
        await Db(f, async db => { var grant = await db.Set<CampusRewardGrant>().SingleAsync(); db.Remove(grant); await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync()); return 0; });
    }
    [Fact]
    public async Task NoStudentClaimRouteAndCatalogKeepsCampusAndDraftAuthorization()
    {
        using var original = new AdminApiFactory(); using var f = Configure(original, new Authority()); var id = await Seed(f); await Seed(f, status: "DRAFT");
        using var student = Client(f, "student"); using var hcm = Client(f, "student-2"); using var anonymous = f.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/campus-rewards")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.GetAsync("/api/campus-rewards?manage=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await student.PostAsJsonAsync($"/api/campus-rewards/{id}/claim", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.PostAsJsonAsync($"/api/campus-rewards/{id}/status", new { expectedVersion = Guid.NewGuid(), status = "PUBLISHED" })).StatusCode);
        var own = await student.GetFromJsonAsync<JsonElement>("/api/campus-rewards"); Assert.Single(own.GetProperty("items").EnumerateArray()); Assert.False(own.GetProperty("items")[0].GetProperty("canClaim").GetBoolean());
        var other = await hcm.GetFromJsonAsync<JsonElement>("/api/campus-rewards"); Assert.Empty(other.GetProperty("items").EnumerateArray());
        using var otherStaff = Client(f, "student-affairs-hcm"); Assert.Equal(HttpStatusCode.Forbidden, (await otherStaff.GetAsync($"/api/campus-rewards/{id}/grants")).StatusCode);
    }
    [Fact]
    public async Task CreateIsIdempotentAndPublishedRulesAreLocked()
    {
        using var original = new AdminApiFactory(); using var f = Configure(original, new Authority()); using var staff = Client(f);
        await Db(f, async db => { db.Semesters.Add(new Semester { SemesterCode = "FA26", StartDate = DateTimeOffset.UtcNow.AddDays(-30), EndDate = DateTimeOffset.UtcNow.AddDays(30) }); await db.SaveChangesAsync(); return 0; });
        var body = new { label = "School colors", description = "Award verified attendance", kind = "COLOR", campusCode = "HAN", semesterId = "FA26", condition = "ACTIVITY_ATTENDANCE", activityId = 901, palette = new { background = "#ffffff", secondary = "#eeeeee", accent = "#ff8800", ink = "#000000" } };
        var first = await staff.PostAsJsonAsync("/api/campus-rewards", body); Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var saved = await first.Content.ReadFromJsonAsync<JsonElement>(); var id = saved.GetProperty("id").GetGuid();
        var retry = await staff.PostAsJsonAsync("/api/campus-rewards", body); Assert.Equal(id, (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
        Assert.Equal(1, await Db(f, db => db.Set<CampusReward>().CountAsync()));
        var published = await staff.PostAsJsonAsync($"/api/campus-rewards/{id}/status", new { expectedVersion = saved.GetProperty("version").GetGuid(), status = "PUBLISHED" }); Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        var version = (await published.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetGuid();
        staff.DefaultRequestHeaders.Remove("Idempotency-Key"); staff.DefaultRequestHeaders.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var change = new { body.label, body.description, body.kind, body.campusCode, body.semesterId, body.condition, body.activityId, body.palette, expectedVersion = version };
        Assert.Equal(HttpStatusCode.Conflict, (await staff.PatchAsJsonAsync($"/api/campus-rewards/{id}", change)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await staff.PostAsJsonAsync($"/api/campus-rewards/{id}/status", new { expectedVersion = Guid.NewGuid(), status = "RETIRED" })).StatusCode);
    }
    [Fact]
    public async Task QuestCompletionNeedsLiveVerifiedEvidenceRatherThanStatusAlone()
    {
        using var original = new AdminApiFactory();
        using var f = Configure(original, new Authority());
        await f.EnsureStudentPolicyAsync();
        var id = await Seed(f, "QUEST_COMPLETED", stock: 1);
        await Db(f, async db =>
        {
            var rule = await db.Set<CampusReward>().SingleAsync(); var quest = new Quest { Title = "Verified quest", SemesterCode = "FA26", CampusCode = "HAN" }; var version = Guid.NewGuid();
            var p = new QuestParticipant { QuestId = quest.Id, StudentUserId = 301, Status = "Completed", CriteriaVersion = version, JoinedAtUtc = DateTimeOffset.UtcNow.AddHours(-1), CriteriaSnapshotJson = JsonSerializer.Serialize(new JoinedQuestCriteria(new QuestCriteria("Academic", [1], f.StudentPolicyVersion), "FA26", "HAN", null, version), Json) };
            rule.QuestId = quest.Id; db.AddRange(quest, p, new QuestCompletionRecord { ParticipantId = p.Id, CriteriaVersion = version, RecordedAt = DateTimeOffset.UtcNow }); await db.SaveChangesAsync(); return 0;
        });
        Assert.Equal(0, await Run(f, id));
        await Db(f, async db =>
        {
            var reward = await db.Set<ClubReward>().SingleAsync(x => x.Id == id);
            var receipt = new ClubRewardRedemption
            {
                RewardId = id, UserId = 303, RewardLabel = reward.Label, RewardVersion = reward.Version,
                GrantIdsJson = reward.GrantIdsJson, PolicyVersion = "CAMPUS_CONDITION_V1", CreatedAt = DateTimeOffset.UtcNow
            };
            db.AddRange(receipt, new CampusRewardGrant { RewardId = id, UserId = 303, ReceiptId = receipt.Id, AwardedAt = receipt.CreatedAt });
            return await db.SaveChangesAsync();
        });
        await f.SeedStudentQuestProofAsync();
        Assert.Equal(1, await Run(f, id));
        Assert.Equal(0, await Run(f, id));
        using var student = Client(f, "student");
        var catalog = await student.GetFromJsonAsync<JsonElement>("/api/campus-rewards");
        var gift = Assert.Single(catalog.GetProperty("items").EnumerateArray());
        Assert.Equal(2, gift.GetProperty("granted").GetInt32());
        Assert.Equal(JsonValueKind.Null, gift.GetProperty("stock").ValueKind);
        Assert.Equal(JsonValueKind.Null, gift.GetProperty("remaining").ValueKind);
        var second = await Seed(f, "QUEST_COMPLETED");
        await Db(f, async db =>
        {
            var rule = await db.Set<CampusReward>().SingleAsync(x => x.Id == second);
            rule.QuestId = (await db.Quests.SingleAsync()).Id;
            db.InvalidatedExperienceSources.Add(new InvalidatedExperienceSource { ActivityId = 1, SessionId = 1 });
            await db.SaveChangesAsync(); return 0;
        });
        Assert.Equal(0, await Run(f, second));
    }
    [Fact]
    public async Task ProofAuthorityFailureDoesNotMintInventory()
    {
        using var original = new AdminApiFactory(); var authority = new Authority(); using var f = Configure(original, authority); var id = await Seed(f); authority.Unavailable = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Run(f, id)); Assert.Equal(0, await Db(f, db => db.Set<CampusRewardGrant>().CountAsync()));
    }
}
