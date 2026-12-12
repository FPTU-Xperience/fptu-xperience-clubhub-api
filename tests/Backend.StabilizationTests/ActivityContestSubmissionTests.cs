using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Models;
using ActivityService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Backend.StabilizationTests;

public sealed partial class ActivityActionContractTests
{
    [Fact]
    public async Task ContestEntriesStayPrivateAndKeepJudgingOpenAfterTheSubmissionDeadline()
    {
        await using var f = await Fixture.Create();
        var (_, id) = await f.Approved(isContest: true);
        using var student = f.Client(100);
        using var otherStudent = f.Client(101);
        using var organizer = f.Client(200);
        var path = $"/api/activities/{id}/contest";
        var submissions = path + "/submissions";
        await f.WithDb(async db =>
        {
            var activity = await db.Activities.SingleAsync();
            activity.PublicationStatus = "PUBLISHED";
            activity.DiscoveryVisibility = "CAMPUS_PUBLIC";
            db.ActivityParticipants.Add(new ActivityParticipant { ActivityId = id, UserId = 100, FullName = "Student 100" });
            await db.SaveChangesAsync();
        });
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+tm1sAAAAASUVORK5CYII=");
        async Task<HttpResponseMessage> Upload(HttpClient client, string key, byte[] bytes)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, submissions);
            request.Headers.Add("Idempotency-Key", key);
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(bytes), "file", "entry.png");
            request.Content = form;
            return await client.SendAsync(request);
        }

        Assert.True((await student.GetFromJsonAsync<JsonElement>(submissions)).GetProperty("canSubmit").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await Upload(otherStudent, "other", png)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(student, "invalid", "not an image"u8.ToArray())).StatusCode);
        using var receipt = await Upload(student, "entry", png);
        Assert.Equal(HttpStatusCode.Created, receipt.StatusCode);
        var entry = await Json(receipt);
        var entryId = entry.GetProperty("id").GetGuid();
        var download = entry.GetProperty("downloadPath").GetString();
        Assert.Equal(entryId, (await Json(await Upload(student, "entry", png))).GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict, (await Upload(student, "new-entry", png)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.GetAsync(submissions + "?review=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherStudent.GetAsync(download)).StatusCode);
        Assert.Equal(png, await student.GetByteArrayAsync(download));
        using var organizerDownload = await organizer.GetAsync(download);
        Assert.Equal(png, await organizerDownload.Content.ReadAsByteArrayAsync());
        Assert.True(organizerDownload.Headers.CacheControl?.NoStore);

        var board = await organizer.GetFromJsonAsync<JsonElement>(path);
        f.Clock.Utc = Instant.AddDays(4);
        await f.WithDb(async db =>
        {
            (await db.Activities.SingleAsync()).Status = ActivityStatuses.Completed;
            await db.SaveChangesAsync();
            await new ActivityContestProcessor(db, new UnexpectedContestHttp(), new ConfigurationBuilder().Build()).Process(id, f.Clock.Utc, default);
            Assert.Null((await db.Set<ActivityContest>().SingleAsync()).FinalizedAt);
        });

        var queue = await organizer.GetFromJsonAsync<JsonElement>(submissions + "?review=true");
        Assert.True(queue.GetProperty("items")[0].GetProperty("canGrade").GetBoolean());
        var score = new { expectedVersion = board.GetProperty("version").GetGuid(), userId = 100,
            submissionId = entryId, kind = "PRODUCT_REVIEW", score = 42, reason = "Reviewed the submission" };
        Assert.Equal(HttpStatusCode.OK, (await Send(organizer, HttpMethod.Post, path + "/scores", score, "grade-entry")).StatusCode);
        var own = await student.GetFromJsonAsync<JsonElement>(submissions);
        Assert.NotEqual(JsonValueKind.Null, own.GetProperty("entry").GetProperty("gradedAtUtc").ValueKind);
        await f.WithDb(async db =>
        {
            await new ActivityContestProcessor(db, new UnexpectedContestHttp(), new ConfigurationBuilder().Build()).Process(id, f.Clock.Utc, default);
            var result = await db.Set<ActivityContest>().SingleAsync();
            Assert.NotNull(result.FinalizedAt);
            Assert.Equal(42m, Assert.Single(await ActivityContestStandings.Read(db, result, default)).Score);
        });
    }
}
