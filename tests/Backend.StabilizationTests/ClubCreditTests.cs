using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AdminService.Data;
using AdminService.Endpoints;
using AdminService.Security;
using AdminService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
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

public sealed class ClubCreditTests
{
    [Fact]
    public async Task AvatarFrameSelectionIsVersionedAndRestrictedToOwnedFrames()
    {
        await using var fixture = await Fixture.Create();
        using var member = fixture.Client(200);
        using var other = fixture.Client(201);
        const string path = "/api/users/me/cosmetics/avatar-frame";
        var frame = Guid.NewGuid();
        var initial = await member.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(JsonValueKind.Null, initial.GetProperty("frameId").ValueKind);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(member, path,
            new { frameId = frame.ToString(), expectedVersion = Guid.Empty }, "unowned", HttpMethod.Put)).StatusCode);
        await fixture.Db(async db =>
        {
            var reward = new ClubReward { ClubId = 1, Label = "Test frame reward", Kind = "FRAME" };
            var receipt = new ClubRewardRedemption { RewardId = reward.Id, UserId = 200, ClubId = 1 };
            db.AddRange(reward, receipt);
            db.Add(new ClubCosmeticDefinition { Id = frame, ClubId = 1, Kind = "FRAME", Label = "Test frame" });
            db.Add(new ClubCosmeticOwnership { UserId = 200, CosmeticId = frame, ReceiptId = receipt.Id });
            await db.SaveChangesAsync();
        });
        var saved = await Send(member, path, new { frameId = frame.ToString(), expectedVersion = Guid.Empty }, "equip", HttpMethod.Put);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(frame.ToString(), (await member.GetFromJsonAsync<JsonElement>(path)).GetProperty("frameId").GetString());
        Assert.Equal(JsonValueKind.Null, (await other.GetFromJsonAsync<JsonElement>(path)).GetProperty("frameId").ValueKind);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(member, path,
            new { frameId = "none", expectedVersion = Guid.Empty }, "stale-unequip", HttpMethod.Put)).StatusCode);
    }

    [Fact]
    public async Task CreditUsesOnlyOwnVerifiedClubLedgerAndNeverSampleMoneyOrExternalPoints()
    {
        await using var f = await Fixture.Create(); using var member = f.Client(200);
        var wallet = await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/wallet/me?userId=201");
        Assert.Equal(200, wallet.GetProperty("userId").GetInt32()); Assert.Equal(100m, wallet.GetProperty("balance").GetDecimal());
        Assert.Equal("CLUB_CREDIT", wallet.GetProperty("unit").GetString());
        Assert.True(wallet.GetProperty("experiencePointsAreNotSpent").GetBoolean());
        await f.Db(async db =>
        {
            var effect = await db.ExperienceLedgerEffects.SingleAsync(x => x.ContributionId == f.ClubContribution);
            db.AddRange(new ExperienceLedgerAllocation { EffectId = effect.Id, Pillar = "ACAD", Amount = 60 },
                new ExperienceLedgerAllocation { EffectId = effect.Id, Pillar = "COMM", Amount = 40 });
            await db.SaveChangesAsync();
        });
        var alias = await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/points/me");
        Assert.Equal(wallet.GetProperty("version").GetGuid(), alias.GetProperty("version").GetGuid());
        Assert.Equal(200m, (await member.GetFromJsonAsync<JsonElement>("/api/clubs/2/wallet/me")).GetProperty("balance").GetDecimal());
        using var empty = f.Client(201);
        Assert.Equal(0m, (await empty.GetFromJsonAsync<JsonElement>("/api/clubs/1/wallet/me")).GetProperty("balance").GetDecimal());
        var ledger = await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/points/me/ledger?page=1&pageSize=1");
        Assert.Equal(1, ledger.GetProperty("totalItems").GetInt32());
        var graph = await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/wallet/me/graph?days=7");
        Assert.Equal(7, graph.GetProperty("points").GetArrayLength()); Assert.Equal(100m, graph.GetProperty("points")[6].GetProperty("balance").GetDecimal());
        Assert.Equal("Asia/Ho_Chi_Minh", graph.GetProperty("timezone").GetString());
    }

    [Theory]
    [InlineData("CLOSING_ACTION")]
    [InlineData("CLOSING_DUTY")]
    public async Task HistoricalClosingAwardsAreSpendableOnceAndReversalsFollowTheSameLedger(string source)
    {
        await using var f = await Fixture.Create(awards: [
            (1, source, 10m), (1, "CLOSING_ACTION", 5m), (2, source, 30m),
            (1, "EXTERNAL", 999m), (1, "REAL_WORLD", 999m)
        ]);
        using var member = f.Client(200);
        using var other = f.Client(201);
        using var owner = f.Client(100);
        const string path = "/api/clubs/1/wallet/me";
        var wallet = await member.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(15m, wallet.GetProperty("balance").GetDecimal());
        Assert.Equal(wallet.GetProperty("version").GetGuid(),
            (await member.GetFromJsonAsync<JsonElement>(path)).GetProperty("version").GetGuid());
        Assert.Equal(0m, (await other.GetFromJsonAsync<JsonElement>(path)).GetProperty("balance").GetDecimal());
        Assert.Equal(30m, (await member.GetFromJsonAsync<JsonElement>("/api/clubs/2/wallet/me")).GetProperty("balance").GetDecimal());
        var ledger = await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/points/me/ledger");
        Assert.Equal(2, ledger.GetProperty("totalItems").GetInt32());
        var graph = await member.GetFromJsonAsync<JsonElement>($"{path}/graph?days=1");
        Assert.Equal(15m, graph.GetProperty("points")[0].GetProperty("balance").GetDecimal());

        var reward = await f.Reward(owner, 5);
        var body = await f.RedeemBody(member, reward);
        var url = $"/api/clubs/1/rewards/{reward.GetProperty("id").GetGuid()}/redeem";
        var receipt = await Json(await Send(member, url, body, "closing-redeem"));
        Assert.Equal(10m, receipt.GetProperty("balance").GetDecimal());
        var replay = await Json(await Send(member, url, body, "closing-redeem"));
        Assert.Equal(receipt.GetProperty("receiptId").GetGuid(), replay.GetProperty("receiptId").GetGuid());
        await f.Db(async db => Assert.Equal(5, await db.ExperienceLedgerEffects.CountAsync()));

        await f.Delta(-10);
        var after = await member.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(15m, after.GetProperty("earnedTotal").GetDecimal());
        Assert.Equal(10m, after.GetProperty("revokedTotal").GetDecimal());
        Assert.Equal(5m, after.GetProperty("spentTotal").GetDecimal());
        Assert.Equal(0m, after.GetProperty("balance").GetDecimal());
    }

    [Fact]
    public async Task RedeemIsVersionedIdempotentAndKeepsXpAndOtherClubBalancesUntouched()
    {
        await using var f = await Fixture.Create(); using var owner = f.Client(100); using var member = f.Client(200);
        var reward = await f.Reward(owner, 80); var body = await f.RedeemBody(member, reward);
        var url = $"/api/clubs/1/rewards/{reward.GetProperty("id").GetGuid()}/redeem";
        var first = await Send(member, url, body, "stable-redemption"); Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var receipt = await first.Content.ReadFromJsonAsync<JsonElement>(); Assert.Equal(20m, receipt.GetProperty("balance").GetDecimal());
        var replay = await Json(await Send(member, url, body, "stable-redemption"));
        Assert.Equal(receipt.GetProperty("receiptId").GetGuid(), replay.GetProperty("receiptId").GetGuid());
        var retry = await Json(await Send(member, url, body, "other-key"));
        Assert.Equal(receipt.GetProperty("receiptId").GetGuid(), retry.GetProperty("receiptId").GetGuid());
        Assert.Equal(20m, (await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/wallet/me")).GetProperty("balance").GetDecimal());
        Assert.Equal(200m, (await member.GetFromJsonAsync<JsonElement>("/api/clubs/2/wallet/me")).GetProperty("balance").GetDecimal());
        var inventory = await member.GetFromJsonAsync<JsonElement>("/api/users/me/cosmetics"); Assert.Equal(1, inventory.GetProperty("totalItems").GetInt32());
        await f.Db(async db => Assert.Equal(100m, await db.ExperienceLedgerEffects.Where(x => x.ContributionId == f.ClubContribution).Select(x => x.Amount).SingleAsync()));
        var receipts = await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/rewards/redemptions/me"); Assert.Equal(1, receipts.GetProperty("totalItems").GetInt32());
        using var other = f.Client(201); Assert.Equal(0, (await other.GetFromJsonAsync<JsonElement>("/api/users/me/cosmetics?userId=200")).GetProperty("totalItems").GetInt32());
    }

    [Fact]
    public async Task ReversalCreatesDebtBlocksEvenFreeClaimsAndRetainsPriorOwnership()
    {
        await using var f = await Fixture.Create(); using var owner = f.Client(100); using var member = f.Client(200);
        var reward = await f.Reward(owner, 80);
        Assert.Equal(HttpStatusCode.OK, (await Send(member, $"/api/clubs/1/rewards/{reward.GetProperty("id").GetGuid()}/redeem", await f.RedeemBody(member, reward), "spend")).StatusCode);
        await f.Delta(-100);
        var wallet = await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/wallet/me"); Assert.Equal(-80m, wallet.GetProperty("balance").GetDecimal()); Assert.True(wallet.GetProperty("hasDebt").GetBoolean());
        var free = await f.Reward(owner, 0);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(member, $"/api/clubs/1/rewards/{free.GetProperty("id").GetGuid()}/redeem", await f.RedeemBody(member, free), "free-after-reversal")).StatusCode);
        Assert.Equal(1, (await member.GetFromJsonAsync<JsonElement>("/api/users/me/cosmetics")).GetProperty("totalItems").GetInt32());
        var graph = await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/wallet/me/graph?days=1"); Assert.Equal(-80m, graph.GetProperty("points")[0].GetProperty("balance").GetDecimal());
    }

    [Fact]
    public async Task PublicationTimeAndCurrentMembershipAreEnforcedAndPriceCannotBeSuppliedOnRedemption()
    {
        await using var f = await Fixture.Create(); using var owner = f.Client(100); using var member = f.Client(200);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(member, "/api/clubs/1/rewards", Draft(1), "not-manager")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(owner, "/api/clubs/2/rewards", Draft(1), "other-club")).StatusCode);
        var reward = await f.Reward(owner, 10, f.Clock.Utc.AddMinutes(1), f.Clock.Utc.AddMinutes(2));
        var url = $"/api/clubs/1/rewards/{reward.GetProperty("id").GetGuid()}/redeem";
        Assert.Equal(HttpStatusCode.Conflict, (await Send(member, url, await f.RedeemBody(member, reward), "not-open")).StatusCode);
        f.Clock.Utc = f.Clock.Utc.AddMinutes(1);
        var wallet = await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/wallet/me");
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(member, url, new { expectedRewardVersion = reward.GetProperty("version").GetGuid(), expectedWalletVersion = wallet.GetProperty("version").GetGuid(), price = 0 }, "spoof-price")).StatusCode);
        f.Authority.MemberActive = false;
        var catalog = await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/rewards");
        Assert.False(catalog.GetProperty("capabilities").GetProperty("canRedeem").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(member, url, await f.RedeemBody(member, reward), "lost-membership")).StatusCode);
        f.Authority.MemberActive = true; f.Clock.Utc = f.Clock.Utc.AddMinutes(1);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(member, url, await f.RedeemBody(member, reward), "closed-boundary")).StatusCode);
        var edited = await Send(owner, $"/api/clubs/1/rewards/{reward.GetProperty("id").GetGuid()}", Draft(0, reward.GetProperty("version").GetGuid()), "edit-published", HttpMethod.Patch);
        Assert.Equal(HttpStatusCode.Conflict, edited.StatusCode);
    }

    [Fact]
    public async Task StaleWalletCannotSpendNewCreditAndLedgerRecordsAreAppendOnly()
    {
        await using var f = await Fixture.Create(); using var owner = f.Client(100); using var member = f.Client(200);
        var reward = await f.Reward(owner, 80); var before = await f.RedeemBody(member, reward); await f.Delta(20);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(member, $"/api/clubs/1/rewards/{reward.GetProperty("id").GetGuid()}/redeem", before, "stale")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(member, $"/api/clubs/1/rewards/{reward.GetProperty("id").GetGuid()}/redeem", await f.RedeemBody(member, reward), "fresh")).StatusCode);
        await f.Db(async db => { var row = await db.Set<ClubRewardRedemption>().SingleAsync(); row.Amount = 0; await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync()); });
    }

    [Fact]
    public async Task BundleChargesPublishedFullPriceOnceGrantsOnlyMissingComponentsAndRetirementKeepsOwnership()
    {
        await using var f = await Fixture.Create(); using var owner = f.Client(100); using var member = f.Client(200);
        var color = await f.Reward(owner, 40);
        await Json(await Send(member, $"/api/clubs/1/rewards/{color.GetProperty("id").GetGuid()}/redeem", await f.RedeemBody(member, color), "own-color"));
        var shapeDraft = await Json(await Send(owner, "/api/clubs/1/rewards", new { label = "Club stamp", description = "Verified PNG", kind = "SHAPE", price = 30, assetUrl = "https://assets.example.test/verified.png" }, "shape-draft"));
        var shape = await Json(await Send(owner, $"/api/clubs/1/rewards/{shapeDraft.GetProperty("id").GetGuid()}/publish", new { expectedVersion = shapeDraft.GetProperty("version").GetGuid() }, "shape-publish"));
        var ids = new[] { color.GetProperty("grants")[0].GetProperty("cosmeticId").GetGuid(), shape.GetProperty("grants")[0].GetProperty("cosmeticId").GetGuid() };
        var draft = await Json(await Send(owner, "/api/clubs/1/rewards", new { label = "Palette and stamp", description = "Bundle", kind = "BUNDLE", price = 70, grantIds = ids }, "bundle-draft"));
        var bundle = await Json(await Send(owner, $"/api/clubs/1/rewards/{draft.GetProperty("id").GetGuid()}/publish", new { expectedVersion = draft.GetProperty("version").GetGuid() }, "bundle-publish"));
        await f.Delta(20);
        var receipt = await Json(await Send(member, $"/api/clubs/1/rewards/{bundle.GetProperty("id").GetGuid()}/redeem", await f.RedeemBody(member, bundle), "bundle-redeem"));
        Assert.Equal(70m, receipt.GetProperty("amount").GetDecimal()); Assert.Equal(10m, receipt.GetProperty("balance").GetDecimal());
        await f.Db(async db => { Assert.Equal(2, await db.Set<ClubCosmeticOwnership>().CountAsync()); Assert.Equal(110m, (await db.Set<ClubCreditWallet>().SingleAsync()).Spent); });
        await Json(await Send(owner, $"/api/clubs/1/rewards/{color.GetProperty("id").GetGuid()}/retire", new { expectedVersion = color.GetProperty("version").GetGuid(), reason = "End of campaign" }, "retire-color"));
        Assert.Equal(2, (await member.GetFromJsonAsync<JsonElement>("/api/users/me/cosmetics")).GetProperty("totalItems").GetInt32());
    }

    [Fact]
    public async Task SqlUpgradePreservesPriorVerifiedXpAndCreatesNoSampleWalletOrEntitlements()
    {
        await using var f = await Fixture.Create(sql: true); using var member = f.Client(200);
        var wallet = await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/wallet/me");
        Assert.Equal(100m, wallet.GetProperty("balance").GetDecimal());
        await f.Db(async db =>
        {
            var prior = await db.Contributions.ToListAsync();
            Assert.Equal(new[] { 100m, 200m, 999m }, prior.Select(x => x.RawPoints).Order().ToArray());
            Assert.All(prior, row => { Assert.Null(row.ClubReviewStatus); Assert.Null(row.CtsvSubmissionStatus); });
        });
        await f.Db(async db => { Assert.Empty(await db.Set<ClubCreditWallet>().ToListAsync()); Assert.Empty(await db.Set<ClubCosmeticOwnership>().ToListAsync()); Assert.Equal(3, await db.ExperienceLedgerEffects.CountAsync()); });
    }

    [Fact]
    public async Task SqlConcurrentDifferentRewardsCannotOverspendOneWallet()
    {
        await using var f = await Fixture.Create(sql: true); using var owner = f.Client(100); using var member = f.Client(200);
        var first = await f.Reward(owner, 80); var second = await f.Reward(owner, 80);
        var body1 = await f.RedeemBody(member, first); var body2 = await f.RedeemBody(member, second);
        var results = await Task.WhenAll(Send(member, $"/api/clubs/1/rewards/{first.GetProperty("id").GetGuid()}/redeem", body1, "parallel-1"),
            Send(member, $"/api/clubs/1/rewards/{second.GetProperty("id").GetGuid()}/redeem", body2, "parallel-2"));
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.OK); Assert.Single(results, x => x.StatusCode == HttpStatusCode.Conflict);
        await f.Db(async db => { Assert.Equal(80m, (await db.Set<ClubCreditWallet>().SingleAsync()).Spent); Assert.Single(await db.Set<ClubRewardRedemption>().ToListAsync()); });
    }

    [Fact]
    public async Task ActivityLinksRequireTheOrganizerAndFollowActivityVisibility()
    {
        await using var f = await Fixture.Create();
        using var owner = f.Client(100);
        using var member = f.Client(200);
        var reward = await f.Reward(owner, 80);
        var id = reward.GetProperty("id").GetGuid();
        const string visible = "/api/clubs/1/rewards/activities/300";
        const string privateActivity = "/api/clubs/1/rewards/activities/301";
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(member, $"{visible}/{id}", new { }, "no-rights", HttpMethod.Put)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(owner, $"/api/clubs/1/rewards/activities/400/{id}", new { }, "other-club", HttpMethod.Put)).StatusCode);
        var foreign = new ClubReward { ClubId = 2, Status = "PUBLISHED" };
        await f.Db(async db => { db.Add(foreign); await db.SaveChangesAsync(); });
        Assert.Equal(HttpStatusCode.NotFound, (await Send(owner, $"{visible}/{foreign.Id}", new { }, "foreign-gift", HttpMethod.Put)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await Send(owner, $"{visible}/{id}", new { }, "link", HttpMethod.Put)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(owner, $"{visible}/{id}", new { }, "link-retry", HttpMethod.Put)).StatusCode);
        Assert.Equal(id, Assert.Single((await member.GetFromJsonAsync<JsonElement>(visible))
            .GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.NoContent, (await Send(owner, $"{privateActivity}/{id}", new { }, "link-draft", HttpMethod.Put)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(privateActivity)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(owner, $"{visible}/{id}", new { }, "unlink", HttpMethod.Delete)).StatusCode);
        Assert.Empty((await member.GetFromJsonAsync<JsonElement>(visible)).GetProperty("items").EnumerateArray());
        await f.Db(async db => Assert.Empty(await db.Set<ClubRewardRedemption>().ToListAsync()));
    }

    [Fact]
    public async Task TenureRewardArrivesOnceAtTheVietnamCalendarMilestoneWithoutChargingCredit()
    {
        await using var f = await Fixture.Create();
        using var owner = f.Client(100);
        using var member = f.Client(200);
        f.Authority.JoinedAt = new DateTimeOffset(2026, 1, 31, 0, 30, 0, TimeSpan.FromHours(7));
        var due = new DateTimeOffset(2026, 2, 28, 0, 30, 0, TimeSpan.FromHours(7));
        f.Clock.Utc = due.ToUniversalTime().AddSeconds(-1);
        var reward = await f.Reward(owner, 80);
        var id = reward.GetProperty("id").GetGuid();
        const string tenure = "/api/clubs/1/rewards/tenure";
        var wallet = await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/wallet/me");
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(owner, $"{tenure}/{id}", new { months = 0 }, "bad-month", HttpMethod.Put)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(member, $"{tenure}/{id}", new { months = 1 }, "no-rights", HttpMethod.Put)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(owner, $"{tenure}/{id}", new { months = 1 }, "set-rule", HttpMethod.Put)).StatusCode);
        await f.DeliverTenure();
        var before = Assert.Single((await member.GetFromJsonAsync<JsonElement>(tenure)).GetProperty("items").EnumerateArray());
        Assert.Equal(due, before.GetProperty("eligibleAt").GetDateTimeOffset());
        Assert.False(before.GetProperty("eligible").GetBoolean());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("receivedAt").ValueKind);

        f.Clock.Utc = due.ToUniversalTime();
        f.Authority.MemberActive = false;
        await f.DeliverTenure();
        await f.Db(async db => Assert.Empty(await db.Set<ClubCosmeticOwnership>().ToListAsync()));
        f.Authority.MemberActive = true;
        await f.DeliverTenure();
        await f.DeliverTenure();
        var returned = await member.GetFromJsonAsync<JsonElement>($"{tenure}?gift={id}");
        Assert.Equal(id, returned.GetProperty("featured").GetProperty("id").GetGuid());
        var after = Assert.Single(returned.GetProperty("items").EnumerateArray());
        Assert.True(after.GetProperty("eligible").GetBoolean());
        Assert.Equal(due, after.GetProperty("receivedAt").GetDateTimeOffset());
        Assert.Single((await member.GetFromJsonAsync<JsonElement>("/api/users/me/cosmetics")).GetProperty("items").EnumerateArray());

        Assert.Equal(HttpStatusCode.NoContent, (await Send(owner, $"{tenure}/{id}", new { }, "remove-rule", HttpMethod.Delete)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(owner, $"{tenure}/{id}", new { months = 1 }, "restore-rule", HttpMethod.Put)).StatusCode);
        await f.DeliverTenure();
        Assert.Equal(wallet.GetProperty("balance").GetDecimal(), (await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/wallet/me")).GetProperty("balance").GetDecimal());
        await f.Db(async db =>
        {
            var receipt = Assert.Single(await db.Set<ClubRewardRedemption>().ToListAsync());
            Assert.Equal(0, receipt.Amount);
            Assert.Equal("CLUB_TENURE_REWARD_V1", receipt.PolicyVersion);
        });
    }


    [Fact]
    public async Task AchievementMissionsUseAuthoritiesAndGrantOnceWithoutCharging()
    {
        await using var fixture = await Fixture.Create();
        using var manager = fixture.Client(100);
        using var student = fixture.Client(200);
        using var affairs = fixture.Client(300);
        fixture.Authority.JoinedAt = fixture.Clock.Utc.AddMonths(-2);
        var reward = await fixture.Reward(manager, 25);
        const string path = "/api/achievement-missions";
        var clubInput = new
        {
            clubId = 1, title = "Hai hoạt động của CLB", kind = "ATTENDANCE", target = 2,
            rewardId = reward.GetProperty("id").GetGuid()
        };
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(student, path, clubInput, "student")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(manager, path, clubInput with { clubId = 2 }, "wrong-club")).StatusCode);
        var clubMission = await Json(await Send(manager, path, clubInput, "new-club"));
        Assert.Equal(clubMission.GetProperty("id").GetGuid(),
            (await Json(await Send(manager, path, clubInput, "new-club"))).GetProperty("id").GetGuid());

        var term = new Semester { SemesterCode = "FALL2026" };
        var campusGift = new ClubReward { Label = "School colors", ClubId = 0, Status = "PUBLISHED", Kind = "COLOR" };
        await fixture.Db(async db =>
        {
            var cosmetic = new ClubCosmeticDefinition { ClubId = 0, Kind = "COLOR", Label = "School colors" };
            campusGift.GrantIdsJson = JsonSerializer.Serialize(new[] { cosmetic.Id });
            db.AddRange(term, cosmetic, campusGift, new CampusReward
            {
                Id = campusGift.Id, CampusCode = "HAN", SemesterId = term.SemesterCode, Condition = "QUEST_COMPLETED", Stock = 1
            });
            await db.SaveChangesAsync();
        });
        var schoolInput = new
        {
            clubId = 0, semester = term.SemesterCode, title = "Thành viên hai tháng", kind = "TENURE", target = 2,
            tenureClubId = 1, rewardId = campusGift.Id
        };
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(manager, path, schoolInput, "manager-school")).StatusCode);
        var schoolMission = await Json(await Send(affairs, path, schoolInput, "new-school"));
        var schoolId = schoolMission.GetProperty("id").GetGuid();
        var clubId = clubMission.GetProperty("id").GetGuid();
        var attendanceSchool = new
        {
            clubId = 0, semester = term.SemesterCode, title = "Hoạt động cấp trường", kind = "ATTENDANCE", target = 2,
            activityIds = new[] { 500, 501 }, rewardId = campusGift.Id
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(affairs, path, attendanceSchool with { activityIds = [500, 700] }, "outside-scope")).StatusCode);
        var schoolActivity = await Json(await Send(affairs, path, attendanceSchool, "school-activity"));
        var schoolActivityId = schoolActivity.GetProperty("id").GetGuid();
        var before = fixture.Clock.Utc.AddDays(-3);
        fixture.Authority.ClubChecks = [new(200, 300, before), new(200, 300, before.AddHours(1)),
            new(200, 301, fixture.Authority.JoinedAt.Value.AddDays(-1))];
        var progress = Assert.Single((await student.GetFromJsonAsync<JsonElement>(path + "?scope=CLUB")).GetProperty("items").EnumerateArray());
        Assert.Equal(1, progress.GetProperty("current").GetInt32());
        Assert.Equal(50, progress.GetProperty("percent").GetInt32());
        await fixture.DeliverMission(clubId);
        await fixture.Db(async db => Assert.Empty(await db.Set<AchievementMissionAward>().ToArrayAsync()));

        fixture.Authority.ClubChecks = [.. fixture.Authority.ClubChecks, new(200, 302, before)];
        fixture.Authority.SchoolChecks = [new(200, 500, before), new(200, 501, before)];
        foreach (var id in new[] { clubId, schoolId, schoolActivityId })
        {
            await fixture.DeliverMission(id);
            await fixture.DeliverMission(id);
        }

        var wallet = await student.GetFromJsonAsync<JsonElement>("/api/clubs/1/wallet/me");
        Assert.Equal(100, wallet.GetProperty("balance").GetDecimal());
        var owned = await student.GetFromJsonAsync<JsonElement>("/api/users/me/cosmetics");
        Assert.Equal(2, owned.GetProperty("items").GetArrayLength());
        await fixture.Db(async db =>
        {
            Assert.Equal(3, await db.Set<AchievementMissionAward>().CountAsync());
            Assert.Equal(3, await db.Set<ClubRewardRedemption>().CountAsync(x => x.Amount == 0));
            Assert.Empty(await db.Set<CampusRewardGrant>().ToArrayAsync());
            Assert.Equal(1, (await db.Set<CampusReward>().SingleAsync()).Stock);
        });
        var pause = await Send(manager, path + "/" + clubId + "/state",
            new { version = clubMission.GetProperty("version").GetGuid(), published = false }, "pause", HttpMethod.Patch);
        Assert.Equal(HttpStatusCode.OK, pause.StatusCode);
        fixture.Authority.MemberActive = false;
        var earned = Assert.Single((await student.GetFromJsonAsync<JsonElement>(path + "?scope=CLUB")).GetProperty("items").EnumerateArray());
        Assert.Equal(100, earned.GetProperty("percent").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, earned.GetProperty("awardedAt").ValueKind);
    }

    private static object Draft(decimal price, Guid? version = null) => new
    {
        label = "Club palette",
        description = "Verified reward",
        kind = "COLOR",
        price,
        palette = new { background = "#112233", secondary = "#445566", accent = "#778899", ink = "#FFFFFF" },
        expectedVersion = version
    };
    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"Fixture HTTP {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }
    private static Task<HttpResponseMessage> Send(HttpClient client, string path, object body, string key, HttpMethod? method = null)
    { var request = new HttpRequestMessage(method ?? HttpMethod.Post, path) { Content = JsonContent.Create(body) }; request.Headers.Add("Idempotency-Key", key); return client.SendAsync(request); }
    private sealed class Clock : TimeProvider { internal DateTimeOffset Utc = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Utc; }
    private sealed class Authority : HttpMessageHandler
    {
        internal bool MemberActive = true;
        internal DateTimeOffset? JoinedAt;
        internal MissionAttendanceRow[] ClubChecks = [];
        internal MissionAttendanceRow[] SchoolChecks = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("accounts/resolve"))
            {
                var ids = (await request.Content!.ReadFromJsonAsync<SchoolAccountQuery>(ct))!.UserIds!;
                return Ok(ids.Select(id => new SchoolAccount(id, $"student{id}@fpt.edu.vn", "Student " + id, "HAN", true, false, true, true)));
            }
            if (path.Contains("/activities/") && path.EndsWith("/scope"))
            {
                var id = int.Parse(path.Split('/')[^2]);
                return Ok(new ActivityExperienceScope(id, id == 400 ? 2 : 1));
            }
            if (path == "/api/v2/activities/300") return Ok(new { id = 300, clubId = 1 });
            if (path == "/api/v2/activities/301") return new(HttpStatusCode.NotFound);
            if (path.EndsWith("/achievement-missions/attendance"))
            {
                var input = (await request.Content!.ReadFromJsonAsync<MissionAttendanceQuery>(ct))!;
                var rows = input.Scope.ClubId == 1 ? ClubChecks : SchoolChecks;
                return input.UserIds.Length > 0
                    ? Ok(new MissionAttendancePage(rows.Where(x => input.UserIds.Contains(x.UserId)).ToArray(), 0))
                    : Ok(input.AfterUserId == 0 && rows.Length > 0 ? new MissionAttendancePage(rows, rows.Max(x => x.UserId)) : new MissionAttendancePage([], 0));
            }
            if (path.EndsWith("/achievement-missions/activities"))
            {
                var input = (await request.Content!.ReadFromJsonAsync<MissionActivityQuery>(ct))!;
                return Ok(new MissionActivityPage(input.ActivityIds.Where(x => x is 500 or 501)
                    .Select(id => new MissionActivityOption(id, "Campus activity " + id)).ToArray(), false));
            }
            if (path.EndsWith("/student/club-scope"))
                return Ok(new StudentClubScope([new(1, "C1", "Club 1", "", "HAN",
                    MemberActive && JoinedAt.HasValue, MemberActive, JoinedAt, Guid.Empty, null)], DateTimeOffset.UtcNow, "1"));
            if (path.EndsWith("/tenure-members"))
            {
                var members = JoinedAt.HasValue && MemberActive && request.RequestUri.Query == "?afterUserId=0"
                    ? new[] { new ClubTenureMember(200, JoinedAt.Value) } : [];
                return Ok(members);
            }
            if (path.EndsWith("/access"))
            {
                var id = int.Parse(new JwtSecurityTokenHandler().ReadJwtToken(request.Headers.Authorization!.Parameter).Subject);
                return Ok(new[] { new ClubAccessSnapshot(1, "Club 1", id == 100, false, id == 100 || MemberActive && id == 200, [100]) });
            }
            if (path.EndsWith("/media/verify"))
            {
                var input = await request.Content!.ReadFromJsonAsync<AuthService.Endpoints.VerifyMediaRequest>(ct);
                return input is { Kind: "club-reward", OwnerId: 1, PublicUrl: "https://assets.example.test/verified.png" }
                    ? Ok(new { publicUrl = input.PublicUrl }) : new(HttpStatusCode.Forbidden);
            }
            if (request.RequestUri.Query == "?userId=") return new(HttpStatusCode.BadRequest);
            var clubId = int.Parse(path.Split('/').Last());
            var member = request.RequestUri.Query.Contains("userId=200", StringComparison.Ordinal) && MemberActive && clubId == 1;
            return Ok(new ClubExperienceAuthority(clubId, "Club " + clubId, "HAN", true, member, member ? JoinedAt : null));
        }
        private static HttpResponseMessage Ok(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
    private sealed class Fixture(WebApplication app, SqliteConnection? sqlite, Authority authority, Clock clock) : IAsyncDisposable
    {
        internal Authority Authority => authority; internal Clock Clock => clock; internal Guid ClubContribution;
        private const string Key = "test-club-credit-only-signing-key-over-32-characters";
        internal static async Task<Fixture> Create(bool sql = false, (int Club, string Type, decimal Amount)[]? awards = null)
        {
            var sqlite = sql ? null : new SqliteConnection("Data Source=:memory:"); if (sqlite is not null) await sqlite.OpenAsync();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" }); builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Issuer"] = "ClubReportHub", ["Jwt:Audience"] = "ClubReportHub.Client", ["Jwt:SigningKey"] = Key, ["Security:InternalWorkflowToken"] = "test-credit-internal" });
            builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);
            builder.Services.AddAuthorization(options => options.AddPolicy(AdminPolicies.AnyActor, policy => policy.RequireAuthenticatedUser()));
            var connection = sql ? new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ADMIN_SERVICE_TEST_CONNECTION_STRING")
                ?? "Server=(localdb)\\ClubManagerApiTests;Integrated Security=True;TrustServerCertificate=True")
            { InitialCatalog = "ClubCreditTests_" + Guid.NewGuid().ToString("N") }.ConnectionString : null;
            builder.Services.AddDbContext<AdminDbContext>(options => { if (sql) options.UseSqlServer(connection, x => x.EnableRetryOnFailure()); else options.UseSqlite(sqlite!); });
            var authority = new Authority(); var client = new HttpClient(authority) { BaseAddress = new Uri("http://authority/") }; var clock = new Clock();
            builder.Services.AddSingleton<TimeProvider>(clock); builder.Services.AddSingleton(new SchoolAccountClient(client, builder.Configuration));
            builder.Services.AddSingleton(new ClubExperienceAuthorityClient(client, builder.Configuration));
            builder.Services.AddSingleton(new ClubAccessClient(client, new MemoryCache(new MemoryCacheOptions()), NullLogger<ClubAccessClient>.Instance));
            builder.Services.AddSingleton(new MediaAttachmentClient(client, builder.Configuration));
            builder.Services.AddSingleton(new ActivitySourceClient(client, builder.Configuration));
            foreach (var service in new[] { "ExperienceActivity", "ExperienceClub" })
                builder.Services.AddHttpClient(service, c => c.BaseAddress = client.BaseAddress)
                    .ConfigurePrimaryHttpMessageHandler(() => authority);
            builder.Services.AddScoped<ClubTenureRewardDelivery>();
            builder.Services.AddScoped<AchievementMissionDelivery>();
            var app = builder.Build(); app.UseAuthentication(); app.UseAuthorization(); app.MapClubCreditEndpoints(); app.MapAchievementMissionEndpoints();
            var fixture = new Fixture(app, sqlite, authority, clock);
            await fixture.Db(async db =>
            {
                if (sql) await db.GetService<IMigrator>().MigrateAsync("20261022143753_AcademicCalendarBySemester"); else await db.Database.EnsureCreatedAsync();
                awards ??= [(1, "CLUB", 100m), (2, "CLUB", 200m), (1, "EXTERNAL", 999m)];
                foreach (var item in awards)
                {
                    var row = new VerifiedContribution { UserId = 200, ClubId = item.Club, SourceType = item.Type, SourceKey = Guid.NewGuid().ToString(), SemesterId = "FALL2026", Status = "APPROVED", RawPoints = item.Amount, CreatedAtUtc = clock.Utc, UpdatedAtUtc = clock.Utc, OccurredAt = clock.Utc };
                    if (item.Type is "CLOSING_ACTION" or "CLOSING_DUTY") row.ActivityId = 2526;
                    var revision = new ContributionRevision { ContributionId = row.Id, Ordinal = 1, Status = row.Status, CreatedAtUtc = clock.Utc };
                    row.CurrentRevisionId = revision.Id;
                    row.RevisionOrdinal = revision.Ordinal;
                    if (item.Club == 1 && fixture.ClubContribution == Guid.Empty) fixture.ClubContribution = row.Id;
                    if (sql)
                    {
                        // Seed the historical schema, before applying newer migrations. The current EF entity
                        // includes referral columns that intentionally do not exist at this upgrade checkpoint.
                        await db.Database.ExecuteSqlInterpolatedAsync($"""
                            INSERT INTO [Contributions] ([Id], [UserId], [ClubId], [SourceType], [SourceKey], [SemesterId],
                                [Title], [Message], [Status], [Version], [RevisionOrdinal], [CurrentRevisionId],
                                [ProposedAttributesJson], [EvidenceRefsJson], [SourceSnapshotJson], [RawPoints],
                                [OccurredAt], [CreatedAtUtc], [UpdatedAtUtc])
                            VALUES ({row.Id}, {row.UserId}, {row.ClubId}, {row.SourceType}, {row.SourceKey}, {row.SemesterId},
                                {row.Title}, {row.Message}, {row.Status}, {row.Version}, {row.RevisionOrdinal}, {row.CurrentRevisionId},
                                {row.ProposedAttributesJson}, {row.EvidenceRefsJson}, {row.SourceSnapshotJson}, {row.RawPoints},
                                {row.OccurredAt}, {row.CreatedAtUtc}, {row.UpdatedAtUtc})
                            """);
                    }
                    else db.Add(row);
                    db.ContributionRevisions.Add(revision);
                    db.Add(new ExperienceLedgerEffect { ContributionId = row.Id, RevisionId = revision.Id, UserId = 200, SemesterId = "FALL2026", EffectType = "AWARD", Amount = item.Amount, VerificationId = Guid.NewGuid(), PolicyVersion = Guid.NewGuid(), FormulaVersion = "VERIFIED_TEST_POLICY", RecordedAt = clock.Utc, OccurredAt = clock.Utc });
                }
                await db.SaveChangesAsync();
                if (sql) await db.Database.MigrateAsync();
            }); await app.StartAsync(); return fixture;
        }
        internal async Task Db(Func<AdminDbContext, Task> action) { await using var scope = app.Services.CreateAsyncScope(); await action(scope.ServiceProvider.GetRequiredService<AdminDbContext>()); }
        internal async Task DeliverTenure()
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ClubTenureRewardDelivery>().ReconcileAsync(1, CancellationToken.None);
        }
        internal async Task DeliverMission(Guid missionId)
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AchievementMissionDelivery>().ReconcileAsync(missionId, CancellationToken.None);
        }

        internal Task Delta(decimal amount) => Db(async db =>
        {
            var contribution = await db.Contributions.SingleAsync(row => row.Id == ClubContribution);
            var revision = new ContributionRevision
            {
                ContributionId = contribution.Id,
                Ordinal = ++contribution.RevisionOrdinal,
                Status = contribution.Status,
                CreatedAtUtc = clock.Utc
            };
            contribution.CurrentRevisionId = revision.Id;
            db.ContributionRevisions.Add(revision);
            db.ExperienceLedgerEffects.Add(new ExperienceLedgerEffect
            {
                ContributionId = contribution.Id,
                RevisionId = revision.Id,
                UserId = 200,
                SemesterId = "FALL2026",
                EffectType = amount < 0 ? "REVOKE" : "ADJUST",
                Amount = amount,
                VerificationId = Guid.NewGuid(),
                PolicyVersion = Guid.NewGuid(),
                FormulaVersion = "VERIFIED_TEST_POLICY",
                RecordedAt = clock.Utc,
                OccurredAt = clock.Utc
            });
            await db.SaveChangesAsync();
        });
        internal HttpClient Client(int id)
        {
            var token = new JwtSecurityToken("ClubReportHub", "ClubReportHub.Client", [new Claim(JwtRegisteredClaimNames.Sub, id.ToString()), new Claim(ClaimTypes.Role, id == 300 ? AuthRoles.StudentAffairsAdmin : id == 100 ? AuthRoles.ClubManager : AuthRoles.ClubMember), new Claim("campus", "HAN")], DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddHours(1), new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256));
            var client = app.GetTestClient(); client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token)); return client;
        }
        internal async Task<JsonElement> Reward(HttpClient owner, decimal price, DateTimeOffset? opens = null, DateTimeOffset? closes = null)
        {
            var draft = await Json(await Send(owner, "/api/clubs/1/rewards", Draft(price), Guid.NewGuid().ToString()));
            return await Json(await Send(owner, $"/api/clubs/1/rewards/{draft.GetProperty("id").GetGuid()}/publish", new { expectedVersion = draft.GetProperty("version").GetGuid(), opensAt = opens, closesAt = closes }, Guid.NewGuid().ToString()));
        }
        internal async Task<object> RedeemBody(HttpClient member, JsonElement reward) => new { expectedRewardVersion = reward.GetProperty("version").GetGuid(), expectedWalletVersion = (await member.GetFromJsonAsync<JsonElement>("/api/clubs/1/wallet/me")).GetProperty("version").GetGuid() };
        public async ValueTask DisposeAsync() { if (sqlite is null) await Db(async db => { await db.Database.EnsureDeletedAsync(); }); await app.DisposeAsync(); if (sqlite is not null) await sqlite.DisposeAsync(); }
    }
}
