using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AdminService.Contracts;
using AdminService.Data;
using AdminService.Services;
using ClubReportHub.Shared.Events;
using ClubReportHub.Shared.Experience;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Backend.StabilizationTests;

public sealed class SemesterTransitionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemindsOnceAndActivatesAtLocalStartWithoutOverwritingPreparedData(bool prepared)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AdminDbContext(new DbContextOptionsBuilder<AdminDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var starts = new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.FromHours(7));
        var previous = new Semester { SemesterCode = "FALL2026", IsActive = true,
            StartDate = starts.AddMonths(-4), EndDate = starts.AddDays(-2) };
        var next = new Semester { SemesterCode = "SPRING2027", StartDate = starts, EndDate = starts.AddMonths(4).AddTicks(-1) };
        db.AddRange(previous, next);
        var source = AddRoster(db, previous, 15);
        AddPolicies(db, previous);
        db.Add(new RawFundingAccount { ClubId = 0, CampusCode = "HCM", SemesterId = previous.SemesterCode,
            Granted = 88000, Available = 76000, Reserved = 12000 });
        if (prepared)
        {
            AddRoster(db, next, 25);
            AddPolicies(db, next);
            db.Add(new RawFundingAccount { ClubId = 0, CampusCode = "HCM", SemesterId = next.SemesterCode,
                Granted = 1400, Available = 1400 });
        }
        await db.SaveChangesAsync();

        var clock = new TestClock(starts.AddDays(-14).AddSeconds(-1));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Security:InternalWorkflowToken"] = "semester-test-only" }).Build();
        using var clients = new Dependencies(previous.SemesterCode, DateOnly.FromDateTime(previous.EndDate.Value.Date).AddDays(3),
            prepared ? new DateOnly(2027, 5, 7) : null);
        var transition = new SemesterTransition(db, new SemesterTransitionClient(clients, config), config, clock);

        await transition.Sweep(default);
        Assert.Empty(await db.OutboxMessages.Where(row => row.EventType == ExperienceRoutingKeys.Notification).ToListAsync());
        clock.Now = starts.AddDays(-14);
        await transition.Sweep(default);
        await transition.Sweep(default);
        var notice = await db.OutboxMessages.SingleAsync(row => row.EventType == ExperienceRoutingKeys.Notification);
        Assert.Equal(ExperienceRoutingKeys.Notification, notice.EventType);
        using var payload = JsonDocument.Parse(notice.Payload);
        Assert.Equal(new[] { 3, 5 }, payload.RootElement.GetProperty("recipientUserIds").EnumerateArray().Select(id => id.GetInt32()));
        Assert.Equal("/ctsv/semesters?view=rollover", payload.RootElement.GetProperty("targetPath").GetString());
        Assert.Equal(prepared, await transition.Review(next.Id, 5, default));

        clock.Now = starts.AddSeconds(-1);
        await transition.Sweep(default);
        Assert.True(await db.Semesters.AnyAsync(row => row.Id == previous.Id && row.IsActive));
        Assert.False(await db.Semesters.AnyAsync(row => row.Id == next.Id && row.IsActive));
        clock.Now = starts;
        await transition.Sweep(default);
        await transition.Sweep(default);
        Assert.Equal(next.Id, (await db.Semesters.SingleAsync(row => row.IsActive)).Id);
        Assert.Single(await db.AuditRecords.Where(row => row.Action == SemesterTransition.StartedAction).ToArrayAsync());
        var roster = await db.Set<SemesterRoster>().SingleAsync(row => row.SemesterId == next.Id);
        var revision = await db.Set<SemesterRosterRevision>().SingleAsync(row => row.Id == roster.RevisionId);
        Assert.Equal(prepared ? null : source.RevisionId, revision.SourceRevisionId);
        Assert.Equal(prepared ? 25 : 15, (await db.Set<SemesterRosterRow>().SingleAsync(row => row.RevisionId == revision.Id)).UserId);
        Assert.Equal(2, await db.ApprovedExperiencePolicies.CountAsync(row => row.SemesterId == next.SemesterCode));
        var funding = await db.Set<RawFundingAccount>().SingleAsync(row => row.SemesterId == next.SemesterCode);
        Assert.Equal(prepared ? 1400 : 88000, funding.Available);
        Assert.Equal(76000, (await db.Set<RawFundingAccount>().SingleAsync(row => row.SemesterId == previous.SemesterCode)).Available);
        Assert.Equal(prepared ? new DateOnly(2027, 5, 7) : DateOnly.FromDateTime(next.EndDate.Value.Date).AddDays(3), clients.NewDeadline);
        Assert.Equal(prepared ? 0 : 1, clients.DeadlineWrites);
    }

    private static SemesterRoster AddRoster(AdminDbContext db, Semester semester, int userId)
    {
        var header = new SemesterRoster { CampusCode = "HCM", SemesterId = semester.Id, Version = Guid.NewGuid(), RevisionId = Guid.NewGuid() };
        db.Add(header);
        db.Add(new SemesterRosterRevision { Id = header.RevisionId, Version = header.Version, RosterId = header.Id });
        db.Add(new SemesterRosterRow { CampusCode = "HCM", RevisionId = header.RevisionId, UserId = userId,
            Email = "student@fpt.edu.vn", StudentCode = "SE100001", Active = true });
        return header;
    }

    private static void AddPolicies(AdminDbContext db, Semester semester)
    {
        var benchmark = new SemesterBenchmarkConfig { SemesterCode = semester.SemesterCode, ApprovalStatus = "APPROVED" };
        db.Add(benchmark);
        foreach (var scope in new[] { "PERIOD", "CUMULATIVE" })
        {
            var row = new ApprovedExperiencePolicy { Scope = scope, BenchmarkId = benchmark.Id,
                SemesterId = semester.SemesterCode, ApprovedAt = semester.StartDate!.Value.AddDays(-20) };
            var policy = new ExperiencePolicyReference(row.Id, "P_B_R_Q_K_V1", row.SemesterId,
                semester.StartDate, semester.EndDate, "APPROVED", "PROJECT", 4, "REVERSE_SOURCE_INVALIDATION");
            row.SnapshotJson = JsonSerializer.Serialize(new ApprovedExperiencePolicySnapshot(policy, benchmark.Id,
                benchmark.ToTauDictionary(), 20, 50, 80, 20, 0.9m, Scope: scope), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            db.Add(row);
        }
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Dependencies(string previous, DateOnly previousDeadline, DateOnly? newDeadline) : HttpMessageHandler, IHttpClientFactory
    {
        public DateOnly? NewDeadline { get; private set; } = newDeadline;
        public int DeadlineWrites { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("http://service.test/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("semester-test-only", request.Headers.GetValues("X-Internal-Workflow-Token").Single());
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/recipients/HCM", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { 3, 5 }) };
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                NewDeadline = body.GetProperty("dueDate").Deserialize<DateOnly>();
                DeadlineWrites++;
                return new(HttpStatusCode.NoContent);
            }
            var deadline = path.EndsWith("/" + previous, StringComparison.Ordinal) ? previousDeadline : NewDeadline;
            return deadline is null ? new(HttpStatusCode.NotFound) :
                new(HttpStatusCode.OK) { Content = JsonContent.Create(new { dueDate = deadline, isActive = true }) };
        }
    }
}
