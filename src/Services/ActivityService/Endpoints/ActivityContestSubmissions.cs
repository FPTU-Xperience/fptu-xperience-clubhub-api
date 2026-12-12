using System.Security.Cryptography;
using ActivityService.Data;
using ActivityService.Models;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using static ActivityService.Endpoints.ActivityActionHelpers;

namespace ActivityService.Endpoints;

public static partial class ActivityContestEndpoints
{
    private const string SubmissionActionPrefix = "submission:";
    private const long SubmissionLimit = 10 * 1024 * 1024;

    private static string SubmissionDownloadPath(int activityId, Guid id) =>
        $"/api/activities/{activityId}/contest/submissions/{id}/download";

    private static IQueryable<ActivityParticipant> Registered(ActivityDbContext db, int activityId) =>
        db.ActivityParticipants.Where(x => x.ActivityId == activityId && x.CancelledAtUtc == null);

    private static bool SubmissionOpen(ClubActivity activity, ActivityContest contest, DateTimeOffset now) =>
        contest.FinalizedAt is null && activity.Status == ActivityStatuses.Scheduled && now < activity.EndTimeUtc;

    private static async Task<ActivityContest> EnabledContest(ActivityDbContext db, int activityId, CancellationToken ct)
    {
        var contest = await db.Set<ActivityContest>().AsNoTracking().SingleOrDefaultAsync(x => x.ActivityId == activityId, ct);
        Require(contest is { Enabled: true }, 404, "CONTEST_NOT_FOUND", "This activity does not have a contest.");
        return contest!;
    }

    private static async Task<IResult> ReadSubmissions(int activityId, bool? review, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var scope = await ActivityResourceEndpoints.Access(activityId, db, http, ct);
        var contest = await EnabledContest(db, activityId, ct);
        var actor = http.User.GetUserId();
        var entries = db.Set<ActivityContestSubmission>().AsNoTracking().Where(x => x.ActivityId == activityId);
        if (review == true)
        {
            Require(CanManage(scope, http), 403, "CONTEST_MANAGEMENT_REQUIRED", "Current activity management is required.");
            var canGrade = contest.FinalizedAt is null && scope.Activity.Status != ActivityStatuses.Cancelled;
            var entriesWithParticipant = await entries.Join(Registered(db, activityId), entry => entry.UserId, participant => participant.UserId,
                    (entry, participant) => new { Entry = entry, participant.FullName })
                .OrderBy(row => row.Entry.GradedAtUtc != null).ThenBy(row => row.Entry.Id).ToArrayAsync(ct);
            return Results.Ok(new
            {
                items = entriesWithParticipant.Select(row => new
                {
                    entry = SubmissionResponse(row.Entry), row.FullName,
                    canGrade = canGrade && row.Entry.UserId != actor
                })
            });
        }

        var own = await entries.SingleOrDefaultAsync(x => x.UserId == actor, ct);
        var registered = await Registered(db, activityId).AnyAsync(x => x.UserId == actor, ct);
        return Results.Ok(new
        {
            entry = own is null ? null : SubmissionResponse(own),
            registered,
            canSubmit = own is null && registered && SubmissionOpen(scope.Activity, contest, Now(http))
        });
    }

    private static async Task<IResult> SubmitEntry(int activityId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        await ActivityResourceEndpoints.Access(activityId, db, http, ct);
        var actor = http.User.GetUserId();
        Require(await Registered(db, activityId).AnyAsync(x => x.UserId == actor, ct),
            403, "CONTEST_PARTICIPANT_REQUIRED", "Register for this contest before submitting an entry.");
        Require(http.Request.HasFormContentType, 415, "MULTIPART_REQUIRED", "Upload one contest entry as multipart form data.");
        Require(http.Request.ContentLength is null or <= SubmissionLimit + 65536, 413, "FILE_TOO_LARGE", "The upload exceeds 10 MB.");
        var limit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = SubmissionLimit + 65536;
        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(ct); }
        catch (InvalidDataException) { return ApiOperations.Error(400, "INVALID_UPLOAD", "The multipart upload is invalid."); }
        Require(form.Files.Count == 1, 400, "ONE_FILE_REQUIRED", "Upload one contest entry.");
        var file = form.Files[0];
        var name = Path.GetFileName(file.FileName.Replace('\\', '/'));
        Require(name.Length is > 0 and <= 200 && !name.Any(char.IsControl), 400, "INVALID_FILE_NAME", "Use a file name of 1–200 characters.");
        Require(file.Length is > 0 and <= SubmissionLimit, 413, "FILE_TOO_LARGE", "The submission file must be between 1 byte and 10 MB.");
        var extension = Path.GetExtension(name).ToLowerInvariant();
        Require(extension is ".pdf" or ".docx" or ".xlsx" or ".png" or ".jpg" or ".jpeg" or ".webp",
            400, "INVALID_FILE_TYPE", "Use PDF, DOCX, XLSX, PNG, JPEG or WebP.");
        var mime = ActivityResourceEndpoints.FileType(name, extension is ".pdf" or ".docx" or ".xlsx" ? "DOCUMENT" : "MEDIA", file.Length);
        using var memory = new MemoryStream();
        await file.CopyToAsync(memory, ct);
        var bytes = memory.ToArray();
        ActivityResourceEndpoints.ValidateFile(bytes, mime);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        return await ApiOperations.ExecuteAsync(http, db, new { name, hash }, async () =>
        {
            var contest = await EnabledContest(db, activityId, ct);
            var activity = await db.Activities.AsNoTracking().SingleAsync(x => x.Id == activityId, ct);
            var now = Now(http);
            Require(SubmissionOpen(activity, contest, now), 409, "CONTEST_SUBMISSION_CLOSED", "The contest is no longer accepting entries.");
            Require(await Registered(db, activityId).AnyAsync(x => x.UserId == actor, ct),
                403, "CONTEST_PARTICIPANT_REQUIRED", "Register for this contest before submitting an entry.");
            Require(!await db.Set<ActivityContestSubmission>().AnyAsync(x => x.ActivityId == activityId && x.UserId == actor, ct),
                409, "CONTEST_ENTRY_EXISTS", "You have already submitted an entry for this contest.");
            var entry = new ActivityContestSubmission { ActivityId = activityId, UserId = actor, FileName = name, SubmittedAtUtc = now };
            db.Add(entry);
            db.Add(new ActivityContestSubmissionFile { SubmissionId = entry.Id, Bytes = bytes });
            return Results.Json(SubmissionResponse(entry), statusCode: StatusCodes.Status201Created);
        }, ct);
    }

    private static async Task<IResult> DownloadSubmission(int activityId, Guid submissionId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var scope = await ActivityResourceEndpoints.Access(activityId, db, http, ct);
        await EnabledContest(db, activityId, ct);
        var actor = http.User.GetUserId();
        var isOrganizer = CanManage(scope, http);
        var entry = await db.Set<ActivityContestSubmission>().AsNoTracking().SingleOrDefaultAsync(x => x.ActivityId == activityId
            && x.Id == submissionId && (x.UserId == actor || isOrganizer), ct);
        Require(entry is not null, 404, "CONTEST_SUBMISSION_NOT_FOUND", "The contest entry is not available.");
        var file = await db.Set<ActivityContestSubmissionFile>().AsNoTracking().SingleAsync(x => x.SubmissionId == submissionId, ct);
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        return Results.File(file.Bytes, "application/octet-stream", entry!.FileName);
    }

    private static object SubmissionResponse(ActivityContestSubmission entry) => new
    {
        entry.Id, entry.UserId, entry.FileName, entry.SubmittedAtUtc, entry.GradedAtUtc,
        downloadPath = SubmissionDownloadPath(entry.ActivityId, entry.Id)
    };
}
