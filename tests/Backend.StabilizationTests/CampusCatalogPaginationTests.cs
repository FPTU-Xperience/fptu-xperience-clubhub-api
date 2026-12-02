using System.Net;
using System.Net.Http;
using System.Text.Json;
using ActivityService.Models;
using Xunit;

namespace Backend.StabilizationTests;

public sealed partial class ActivityActionContractTests
{
    [Fact]
    public async Task CampusCatalogPagesAllCreatedActivitiesWithoutLosingDraftsAndScopesSemesterBeforePaging()
    {
        await using var f = await Fixture.Create();
        await f.WithDb(async db =>
        {
            for (var i = 0; i < 105; i++) db.Activities.Add(new ClubActivity
            {
                Title = "Campus draft " + i,
                Description = "Created by school",
                OrganizerCampusCode = "HN",
                SemesterId = i < 102 ? "FA2026" : "SU2026",
                PublicationStatus = "DRAFT",
                IsInternal = false,
                CreatedByUserId = 202,
                StartTimeUtc = Instant.AddDays(3),
                EndTimeUtc = Instant.AddDays(3).AddHours(1)
            });
            db.Activities.Add(new ClubActivity { Title = "Foreign campus", OrganizerCampusCode = "HCM", SemesterId = "FA2026" });
            db.Activities.Add(new ClubActivity { Title = "Ordinary club activity", ClubId = 1, OrganizerCampusCode = "HN", SemesterId = "FA2026" });
            await db.SaveChangesAsync();
        });
        using var reviewer = f.Client(202);
        var first = await Json(await reviewer.GetAsync("/api/activities/campus?semesterId=FA2026&page=1&pageSize=100"));
        Assert.Equal(102, first.GetProperty("totalItems").GetInt32());
        Assert.Equal(2, first.GetProperty("totalPages").GetInt32());
        Assert.Equal(100, first.GetProperty("items").GetArrayLength());
        Assert.Equal("DRAFT", first.GetProperty("items")[0].GetProperty("publicationStatus").GetString());
        var second = await Json(await reviewer.GetAsync("/api/activities/campus?semesterId=FA2026&page=2&pageSize=100"));
        Assert.Equal(2, second.GetProperty("items").GetArrayLength());
        Assert.DoesNotContain("Foreign campus", first.GetRawText());
        Assert.DoesNotContain("Ordinary club activity", first.GetRawText());
        Assert.Equal(HttpStatusCode.BadRequest, (await reviewer.GetAsync("/api/activities/campus?pageSize=101")).StatusCode);
        var legacy = await Json(await reviewer.GetAsync("/api/activities/campus"));
        Assert.Equal(JsonValueKind.Array, legacy.ValueKind);
    }
}
