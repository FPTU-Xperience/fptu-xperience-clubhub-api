using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Data;
using ActivityService.Models;
using ActivityService.Services;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Experience;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Backend.StabilizationTests;

public sealed class ClubDisbandEffectsTests
{
    [Fact]
    public async Task ClubDisbandRequiresProofAndCancelsUpcomingClubActivitiesExactlyOnce()
    {
        await using var db = new ActivityDbContext(new DbContextOptionsBuilder<ActivityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var now = new DateTimeOffset(2026, 12, 9, 5, 0, 0, TimeSpan.Zero);
        var reservation = Guid.NewGuid();
        db.Activities.AddRange(
            new ClubActivity { Id = 1, ClubId = 7, Title = "Upcoming", StartTimeUtc = now.AddDays(1), Status = ActivityStatuses.Scheduled, FundingReservationId = reservation },
            new ClubActivity { Id = 2, ClubId = 7, Title = "Campus", OrganizerCampusCode = "HN", StartTimeUtc = now.AddDays(1), Status = ActivityStatuses.Scheduled },
            new ClubActivity { Id = 3, ClubId = 7, Title = "Completed", StartTimeUtc = now.AddDays(-1), Status = ActivityStatuses.Completed });
        db.Sessions.Add(new ActivitySession { Id = 1, ActivityId = 1, StartTimeUtc = now.AddDays(1), EndTimeUtc = now.AddDays(1).AddHours(1) });
        db.Add(new ActivityBooking { SessionId = 1, CampusCode = "HN", Status = "CONFIRMED", StartsAtUtc = now.AddDays(1), EndsAtUtc = now.AddDays(1).AddHours(1) });
        await db.SaveChangesAsync();

        using var transport = new ProofTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("http://clubs.fixture.invalid") };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Security:InternalWorkflowToken"] = "test-proof-token" }).Build();
        var worker = new ActivityExperienceEventHandler(db, new CurrentUserProfileClient(http, configuration), new ClubExperienceAuthorityClient(http, configuration));
        var evt = new ClubDisbandedEvent(Guid.NewGuid(), now, 7, 19, "HN", 23, "Club closed");
        var payload = JsonSerializer.SerializeToElement(evt, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Task Consume() => worker.ProcessAsync(evt.EventId, ExperienceRoutingKeys.ClubDisbanded, payload, default);
        Assert.True(worker.Handles(ExperienceRoutingKeys.ClubDisbanded));
        await Assert.ThrowsAsync<HttpRequestException>(Consume);
        Assert.Empty(await db.ExperienceInbox.ToListAsync());
        transport.Proof = new(19, 7, "HN", 23, now);
        await Consume();
        await Consume();

        Assert.Equal(ActivityStatuses.Cancelled, (await db.Activities.FindAsync(1))!.Status);
        Assert.Equal(ActivityStatuses.Scheduled, (await db.Activities.FindAsync(2))!.Status);
        Assert.Equal(ActivityStatuses.Completed, (await db.Activities.FindAsync(3))!.Status);
        Assert.Equal("CANCELLED", (await db.Sessions.SingleAsync()).Status);
        Assert.Equal("CANCELLED", (await db.Set<ActivityBooking>().SingleAsync()).Status);
        var cancellation = Assert.Single(await db.OutboxMessages.Where(row => row.EventType == ExperienceRoutingKeys.SourceCancelled).ToListAsync());
        var decoded = JsonSerializer.Deserialize<ExperienceSourceCancelledEvent>(cancellation.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(reservation, decoded!.FundingReservationId);
        Assert.Single(await db.ExperienceInbox.ToListAsync());
    }

    private sealed class ProofTransport : HttpMessageHandler
    {
        public ClubDisbandProof? Proof { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/api/internal/experience/clubs/7/disbands/19", request.RequestUri?.AbsolutePath);
            Assert.Equal("test-proof-token", Assert.Single(request.Headers.GetValues("X-Internal-Workflow-Token")));
            return Task.FromResult(Proof is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Proof) });
        }
    }
}
