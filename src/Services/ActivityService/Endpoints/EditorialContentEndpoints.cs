using System.Text.Json;
using ActivityService.Data;
using ActivityService.Models;
using ActivityService.Services;
using ClubReportHub.Shared.Experience;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using static ActivityService.Endpoints.ActivityActionHelpers;

namespace ActivityService.Endpoints;

internal static class EditorialContentEndpoints
{
    private const long UploadLimit = 25 * 1024 * 1024;
    private const long ContentQuota = 50 * 1024 * 1024;
    private static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".doc", ".docx", ".xls", ".xlsx" };
    private static readonly HashSet<string> PreviewMedia = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".mp4", ".webm" };

    internal static void MapEditorialContentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = SafeGroup(app, "/api/activities/editorial/{scope}/{ownerId:int}");
        group.MapGet("", Read);
        group.MapPut("", Save).DisableAntiforgery();
        group.MapGet("/files/{fileId:guid}/download", Download);
    }

    private sealed record FileInfo(Guid Id, string Name, string MimeType, string Kind, long SizeBytes, string? PublicUrl);
    private sealed record PublicFileInput(Guid Id, string Name, string Url);

    private static async Task<bool> CanEdit(string scope, int ownerId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        Require(ownerId > 0 && scope is "activity" or "club" or "application", 404, "CONTENT_NOT_FOUND", "Content scope is unavailable.");
        if (scope == "activity")
            return ActivityResourceEndpoints.Capabilities(await ActivityResourceEndpoints.Access(ownerId, db, http, ct)).CanManage;
        if (scope == "application")
        {
            var application = await db.Set<ActivityApplication>().AsNoTracking().SingleOrDefaultAsync(row => row.Id == ownerId, ct);
            Require(application is not null, 404, "APPLICATION_NOT_FOUND", "Application not found.");
            var access = await Authorize(application!.ClubId, http, ct);
            var canManage = access.Can("event.registrations.manage");
            Require((canManage || access.Reviewer) && application.CampusCode == access.Club.CampusCode,
                404, "APPLICATION_NOT_FOUND", "Application not found.");
            return canManage && application.Status is "DRAFT" or "REVISION_REQUESTED";
        }
        var authority = await Authorize(ownerId, http, ct);
        return authority.Can("club.profile.write");
    }

    private static string Key(string scope, int ownerId) => $"{scope}:{ownerId}";

    private static IQueryable<FileInfo> Files(ActivityDbContext db, string key) => db.Set<EditorialFile>()
        .AsNoTracking().Where(row => row.ContentId == key).Select(row => new FileInfo(row.Id, row.Name, row.MimeType, row.Kind,
            row.SizeBytes, row.StorageKey.StartsWith("https://") ? row.StorageKey : null));

    private sealed record InheritedAttachments(string Key, Guid[] Ids);

    private static async Task<InheritedAttachments?> GetInheritedAttachments(string scope, int ownerId, ActivityDbContext db, CancellationToken ct)
    {
        if (scope != "activity") return null;
        var source = await (
            from execution in db.Set<ActivityExecution>().AsNoTracking()
            join application in db.Set<ActivityApplication>().AsNoTracking() on execution.ApplicationId equals application.Id
            join activity in db.Activities.AsNoTracking() on execution.ActivityId equals activity.Id
            where activity.Id == ownerId && application.Status == "APPROVED" && application.ClubId == activity.ClubId
            select new { application.Id, activity.Description }
        ).SingleOrDefaultAsync(ct);
        const string marker = "clubhub-rich-text:v1\n";
        if (source?.Description is not string description || !description.StartsWith(marker, StringComparison.Ordinal)) return null;
        var ids = new HashSet<Guid>();
        try
        {
            using var document = JsonDocument.Parse(description[marker.Length..]);
            ReadAttachmentIds(document.RootElement, ids);
        }
        catch (JsonException) { return null; }
        return new(Key("application", source.Id), ids.ToArray());
    }

    private static void ReadAttachmentIds(JsonElement nodes, HashSet<Guid> ids)
    {
        if (nodes.ValueKind != JsonValueKind.Array) return;
        foreach (var node in nodes.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object) continue;
            if (node.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.String && file.TryGetGuid(out var id))
                ids.Add(id);
            if (node.TryGetProperty("children", out var children)) ReadAttachmentIds(children, ids);
        }
    }

    private static async Task<IResult> Read(string scope, int ownerId, ActivityDbContext db, HttpContext http, CancellationToken ct)
    {
        var canEdit = await CanEdit(scope, ownerId, db, http, ct);
        var key = Key(scope, ownerId);
        var content = await db.Set<EditorialContent>().AsNoTracking().SingleOrDefaultAsync(row => row.Id == key, ct);
        var inherited = await GetInheritedAttachments(scope, ownerId, db, ct);
        List<FileInfo> inheritedFiles = inherited is { Ids.Length: > 0 }
            ? (await Files(db, inherited.Key).ToListAsync(ct)).Where(file => inherited.Ids.Contains(file.Id)).ToList() : [];
        http.Response.Headers.CacheControl = "private, no-store";
        return Results.Ok(new { body = content?.Body, version = content?.Version, canEdit,
            files = await Files(db, key).ToListAsync(ct), inheritedFiles });
    }

    private static async Task<IResult> Save(string scope, int ownerId, ActivityDbContext db, [FromServices] IEditorialFileStorage storage,
        HttpContext http, CancellationToken ct)
    {
        Require(await CanEdit(scope, ownerId, db, http, ct), 403, "CONTENT_MANAGEMENT_REQUIRED", "Current content management authority is required.");
        Require(http.Request.HasFormContentType, 415, "MULTIPART_REQUIRED", "Provide text and files using multipart form data.");
        Require(http.Request.ContentLength is null || http.Request.ContentLength <= UploadLimit, 413, "CONTENT_TOO_LARGE", "The maximum combined upload is 25 MB.");
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = UploadLimit;
        var form = await http.Request.ReadFormAsync(ct);
        var body = form["body"].ToString();
        Require(body.Length <= 30000, 400, "CONTENT_LENGTH", "Content supports up to 30,000 characters.");
        var version = form["version"].ToString();
        var keep = JsonSerializer.Deserialize<Guid[]>(form["retain"].ToString(), Json) ?? [];
        var publicFiles = form.TryGetValue("publicFiles", out var encodedPublicFiles)
            ? JsonSerializer.Deserialize<PublicFileInput[]>(encodedPublicFiles.ToString(), Json) ?? [] : [];
        Require(keep.Length + form.Files.Count + publicFiles.Length <= 20 && keep.Distinct().Count() == keep.Length,
            400, "CONTENT_FILE_LIMIT", "Use up to 20 distinct files.");

        var key = Key(scope, ownerId);
        var row = await db.Set<EditorialContent>().SingleOrDefaultAsync(item => item.Id == key, ct);
        Require(row is null ? version.Length == 0 : Guid.TryParse(version, out var expected) && row.Version == expected,
            409, "STALE_CONTENT", "Reload content before saving changes.");
        var previous = await Files(db, key).ToListAsync(ct);
        Require(keep.All(id => previous.Any(file => file.Id == id)), 400, "INVALID_CONTENT_FILE", "Retain files from this content only.");
        var retainedBytes = previous.Where(f => keep.Contains(f.Id)).Sum(f => f.SizeBytes);
        Require(retainedBytes + form.Files.Sum(f => f.Length) <= ContentQuota,
            413, "CONTENT_QUOTA", "Content supports up to 50 MB of files.");

        var ids = new HashSet<Guid>(previous.Select(f => f.Id));
        var uploads = new List<(EditorialFile File, byte[] Bytes)>();
        foreach (var file in form.Files)
        {
            Require(Guid.TryParseExact(file.Name, "D", out var fileId) && ids.Add(fileId), 400, "INVALID_CONTENT_FILE", "Provide a unique file identifier.");
            var name = ValidateName(file.FileName);
            var (kind, mime) = FileType(name, file.Length);
            Require(file.ContentType is "" or "application/octet-stream" || file.ContentType == mime, 400, "FILE_TYPE_MISMATCH", "File type and extension must agree.");
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            var bytes = buffer.ToArray();
            if (mime != EditorialPublicMedia.BinaryContentType) ActivityResourceEndpoints.ValidateFile(bytes, mime);
            var entityFolder = scope switch
            {
                "club" => "clubs",
                "application" => "activity-applications",
                _ => "activities"
            };
            var typeFolder = kind == "DOCUMENT" ? "documents" : "media";
            var extension = mime == EditorialPublicMedia.BinaryContentType ? ".bin" : Path.GetExtension(name).ToLowerInvariant();
            var objectKey = $"{entityFolder}/{ownerId}/{typeFolder}/{Guid.NewGuid():N}{extension}";
            uploads.Add((new EditorialFile { Id = fileId, ContentId = key, Name = name, MimeType = mime, Kind = kind,
                StorageKey = objectKey, SizeBytes = bytes.LongLength }, bytes));
        }

        var verifiedFiles = new List<EditorialFile>();
        if (publicFiles.Length > 0)
        {
            var media = http.RequestServices.GetRequiredService<MediaAttachmentClient>();
            foreach (var file in publicFiles)
            {
                Require(file is not null && file.Id != Guid.Empty && ids.Add(file.Id),
                    400, "INVALID_CONTENT_FILE", "Provide a unique file identifier.");
                var name = ValidateName(file!.Name);
                Require(!string.IsNullOrWhiteSpace(file.Url), 400, "INVALID_PUBLIC_FILE", "Provide a public upload intent URL.");
                var verified = await media.VerifyAsync(file.Url, null, EditorialPublicMedia.Kind(scope), ownerId, http, ct, name);
                Require(verified.StatusCode == 200, verified.StatusCode, verified.Code ?? "INVALID_PUBLIC_FILE", "Could not verify this public attachment.");
                var publicUrl = verified.PublicUrl;
                var mime = verified.ContentType;
                var size = verified.SizeBytes ?? 0;
                Require(publicUrl is { Length: <= 260 } && mime is not null && size > 0 && size <= EditorialPublicMedia.MaximumBytes(mime),
                    400, "INVALID_PUBLIC_FILE", "Invalid public attachment metadata.");
                var (kind, expectedMime) = FileType(name, size);
                Require(expectedMime == mime,
                    400, "FILE_TYPE_MISMATCH", "File type and extension must agree.");
                verifiedFiles.Add(new EditorialFile { Id = file.Id, ContentId = key, Name = name, MimeType = mime!,
                    Kind = kind, StorageKey = publicUrl!, SizeBytes = size });
            }
            var incomingBytes = form.Files.Sum(file => file.Length) + verifiedFiles.Sum(file => file.SizeBytes);
            Require(incomingBytes <= UploadLimit, 413, "CONTENT_TOO_LARGE", "The maximum combined upload is 25 MB.");
            Require(retainedBytes + incomingBytes <= ContentQuota, 413, "CONTENT_QUOTA", "Content supports up to 50 MB of files.");
        }

        var removedIds = previous.Where(file => !keep.Contains(file.Id)).Select(file => file.Id).ToArray();
        var removedKeys = await db.Set<EditorialFile>().AsNoTracking().Where(file => file.ContentId == key && removedIds.Contains(file.Id))
            .Select(file => file.StorageKey).ToListAsync(ct);
        foreach (var id in removedIds)
            db.Remove(new EditorialFile { Id = id });
        if (row is null)
        {
            row = new EditorialContent { Id = key };
            db.Add(row);
        }
        row.Body = body;
        row.Version = Guid.NewGuid();
        var uploadedKeys = new List<string>();
        var saving = false;
        try
        {
            foreach (var (file, bytes) in uploads)
            {
                uploadedKeys.Add(file.StorageKey);
                await storage.Upload(file.StorageKey, bytes, file.MimeType, ct);
                db.Add(file);
            }
            db.AddRange(verifiedFiles);
            ct.ThrowIfCancellationRequested();
            saving = true;
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await Cleanup(storage, uploadedKeys, http);
            return Results.Conflict(new { message = "Reload content before saving changes." });
        }
        catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
        {
            await Cleanup(storage, uploadedKeys, http);
            return Results.Conflict(new { message = "Reload content before saving changes." });
        }
        catch (HttpRequestException)
        {
            await Cleanup(storage, uploadedKeys, http);
            return Results.Problem("R2 did not confirm the file upload.", statusCode: 503);
        }
        catch (OperationCanceledException) when (!saving)
        {
            await Cleanup(storage, uploadedKeys, http);
            throw;
        }
        await Cleanup(storage, removedKeys, http);
        return Results.Ok(new { body = row.Body, version = row.Version, canEdit = true, files = await Files(db, key).ToListAsync(ct) });
    }

    private static (string Kind, string Mime) FileType(string name, long size)
    {
        var extension = Path.GetExtension(name);
        var kind = PreviewMedia.Contains(extension) ? "MEDIA" : "DOCUMENT";
        if (kind == "MEDIA" || Documents.Contains(extension))
            return (kind, ActivityResourceEndpoints.FileType(name, kind, size));

        Require(size > 0 && size <= EditorialPublicMedia.MaximumBytes(EditorialPublicMedia.BinaryContentType),
            413, "FILE_TOO_LARGE", "Attachments support up to 20 MB.");
        return (kind, EditorialPublicMedia.BinaryContentType);
    }

    private static string ValidateName(string? value)
    {
        var name = Path.GetFileName((value ?? "").Replace('\\', '/'));
        Require(name.Length is > 0 and <= 200 && !name.Any(char.IsControl), 400, "INVALID_FILE_NAME", "Use a file name of 1–200 characters.");
        return name;
    }

    private static async Task Cleanup(IEditorialFileStorage storage, IEnumerable<string> keys, HttpContext http)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var key in keys.Where(key => !key.StartsWith("https://", StringComparison.Ordinal)))
        {
            try { await storage.Delete(key, timeout.Token); }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            { http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("EditorialFiles").LogWarning("Could not clean up editorial object {ObjectKey}.", key); }
        }
    }

    private static async Task<IResult> Download(string scope, int ownerId, Guid fileId, ActivityDbContext db,
        [FromServices] IEditorialFileStorage storage, [FromServices] IHttpClientFactory clients, HttpContext http, CancellationToken ct)
    {
        await CanEdit(scope, ownerId, db, http, ct);
        var key = Key(scope, ownerId);
        var inherited = await GetInheritedAttachments(scope, ownerId, db, ct);
        var inheritedKey = inherited?.Ids.Contains(fileId) == true ? inherited.Key : null;
        var file = await db.Set<EditorialFile>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == fileId && (row.ContentId == key || row.ContentId == inheritedKey), ct);
        if (file is null) return Results.NotFound();
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        if (file.StorageKey.StartsWith("https://", StringComparison.Ordinal))
            return Results.Redirect(file.StorageKey);
        var client = clients.CreateClient();
        http.Response.RegisterForDispose(client);
        var response = await client.GetAsync(await storage.DownloadUrl(file.StorageKey, ct), HttpCompletionOption.ResponseHeadersRead, ct);
        http.Response.RegisterForDispose(response);
        response.EnsureSuccessStatusCode();
        return Results.File(await response.Content.ReadAsStreamAsync(ct), file.MimeType, file.Name);
    }
}
