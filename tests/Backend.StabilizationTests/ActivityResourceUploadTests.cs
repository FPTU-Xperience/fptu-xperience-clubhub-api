using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text;
using ActivityService.Models;
using ActivityService.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backend.StabilizationTests;

public sealed partial class ActivityResourceContractTests
{
    private sealed class TestEditorialFileStorage : IEditorialFileStorage
    {
        public Dictionary<string, byte[]> Objects { get; } = new();

        public Task Upload(string key, byte[] bytes, string mime, CancellationToken ct)
        {
            Objects.Add(key, bytes);
            return Task.CompletedTask;
        }

        public Task<string> DownloadUrl(string key, CancellationToken ct) => throw new NotSupportedException();

        public Task Delete(string key, CancellationToken ct)
        {
            Objects.Remove(key);
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("activity", "activities")]
    [InlineData("club", "clubs")]
    public async Task EditorialSaveUsesEntityStorageAndRequiresManagement(string scope, string folder)
    {
        await using var f = await Fixture.Create();
        using var manager = f.Client(200);
        using var member = f.Client(100);
        var storage = (TestEditorialFileStorage)f.App.Services.GetRequiredService<IEditorialFileStorage>();
        var path = $"/api/activities/editorial/{scope}/1";
        var id = Guid.NewGuid();
        var imageId = Guid.NewGuid();
        var body = $"**Workshop**\n\n[Handout](attachment:{id:D})\n\n![Preview](attachment:{imageId:D})";
        const string pdf = "%PDF-1.4\n%%EOF";
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+tm1sAAAAASUVORK5CYII=");

        async Task<HttpResponseMessage> Save(HttpClient actor, string version, bool includeFiles)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(includeFiles ? body : "Updated content"), "body");
            form.Add(new StringContent(version), "version");
            form.Add(new StringContent("[]"), "retain");
            if (includeFiles)
            {
                var file = new ByteArrayContent(Encoding.UTF8.GetBytes(pdf));
                file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                form.Add(file, id.ToString("D"), "overview.pdf");
                var image = new ByteArrayContent(pngBytes);
                image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(image, imageId.ToString("D"), "preview.png");
            }
            return await actor.PutAsync(path, form);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await Save(member, "", true)).StatusCode);
        Assert.Empty(storage.Objects);
        var response = await Save(manager, "", true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await Json(response);
        var version = saved.GetProperty("version").GetString()!;
        var view = await Json(await member.GetAsync(path));
        Assert.Equal(body, view.GetProperty("body").GetString());
        Assert.False(view.GetProperty("canEdit").GetBoolean());
        Assert.Equal(2, view.GetProperty("files").GetArrayLength());
        Assert.Equal(HttpStatusCode.Conflict, (await Save(manager, "", false)).StatusCode);
        await f.Db(async db =>
        {
            var files = await db.Set<EditorialFile>().ToListAsync();
            var document = Assert.Single(files, file => file.Kind == "DOCUMENT");
            var image = Assert.Single(files, file => file.Kind == "MEDIA");
            Assert.StartsWith($"{folder}/1/documents/", document.StorageKey);
            Assert.StartsWith($"{folder}/1/media/", image.StorageKey);
            Assert.Equal(pdf, Encoding.UTF8.GetString(storage.Objects[document.StorageKey]));
            Assert.Equal(pngBytes, storage.Objects[image.StorageKey]);
        });
        Assert.Equal(HttpStatusCode.OK, (await Save(manager, version, false)).StatusCode);
        Assert.Empty(storage.Objects);
    }

    [Theory]
    [InlineData("handout.pdf", "handout.pdf", "application/pdf")]
    [InlineData("archive.zip", "verified.bin", "application/octet-stream")]
    public async Task EditorialSaveAttachesOnlyVerifiedPublicUrlAndKeepsInternalFilesProtected(string name, string verifiedFile, string mime)
    {
        await using var f = await Fixture.Create();
        using var manager = f.Client(200);
        using var member = f.Client(100);
        var internalId = Guid.NewGuid();
        var publicId = Guid.NewGuid();
        const string path = "/api/activities/editorial/activity/1";

        async Task<HttpResponseMessage> Save(HttpClient actor, string url)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("Mixed attachments"), "body");
            form.Add(new StringContent(""), "version");
            form.Add(new StringContent("[]"), "retain");
            form.Add(new StringContent(JsonSerializer.Serialize(new[] { new { id = publicId, name, url } })), "publicFiles");
            var file = new ByteArrayContent("internal text"u8.ToArray());
            file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(file, internalId.ToString("D"), "internal.txt");
            return await actor.PutAsync(path, form);
        }

        var staging = $"https://media.example.test/staging/{name}";
        Assert.Equal(HttpStatusCode.Forbidden, (await Save(member, staging)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Save(manager, "https://example.test/unverified.pdf")).StatusCode);
        var result = await Save(manager, staging);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var rows = (await Json(result)).GetProperty("files").EnumerateArray().ToArray();
        var external = Assert.Single(rows, row => row.GetProperty("id").GetGuid() == publicId);
        var internalFile = Assert.Single(rows, row => row.GetProperty("id").GetGuid() == internalId);
        Assert.Equal($"https://media.example.test/activities/1/documents/{verifiedFile}", external.GetProperty("publicUrl").GetString());
        Assert.Equal(name, external.GetProperty("name").GetString());
        Assert.Equal(mime, external.GetProperty("mimeType").GetString());
        Assert.Equal(JsonValueKind.Null, internalFile.GetProperty("publicUrl").ValueKind);
        var storage = (TestEditorialFileStorage)f.App.Services.GetRequiredService<IEditorialFileStorage>();
        Assert.StartsWith("activities/1/documents/", Assert.Single(storage.Objects.Keys));
    }

    [Fact]
    public async Task ProposalFilesStayPrivateUntilReferencedByApprovedActivity()
    {
        await using var f = await Fixture.Create();
        using var manager = f.Client(200);
        using var member = f.Client(100);
        var visible = Guid.NewGuid();
        var unreferenced = Guid.NewGuid();
        await f.Db(async db =>
        {
            db.Add(new ActivityApplication { Id = 7, ClubId = 1, CampusCode = "HN", Status = "DRAFT" });
            await db.SaveChangesAsync();
        });

        const string path = "/api/activities/editorial/application/7";
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(path)).StatusCode);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(""), "body");
        form.Add(new StringContent(""), "version");
        form.Add(new StringContent("[]"), "retain");
        foreach (var id in new[] { visible, unreferenced })
        {
            var bytes = new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.4\n%%EOF"));
            bytes.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(bytes, id.ToString("D"), "guide.pdf");
        }
        var saved = await manager.PutAsync(path, form);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var storage = (TestEditorialFileStorage)f.App.Services.GetRequiredService<IEditorialFileStorage>();
        Assert.Equal(2, storage.Objects.Count);
        Assert.All(storage.Objects.Keys, key => Assert.StartsWith("activity-applications/7/documents/", key));

        var beforeApproval = await Json(await member.GetAsync("/api/activities/editorial/activity/1"));
        Assert.Empty(beforeApproval.GetProperty("inheritedFiles").EnumerateArray());
        await f.Db(async db =>
        {
            var application = await db.Set<ActivityApplication>().SingleAsync(row => row.Id == 7);
            application.Status = "APPROVED";
            db.Add(new ActivityExecution { ActivityId = 1, ApplicationId = 7, IsPublished = true });
            var activity = await db.Activities.SingleAsync(row => row.Id == 1);
            activity.Description = "clubhub-rich-text:v1\n" + $$"""[{"tag":"p","children":[{"file":"{{visible:D}}"}]}]""";
            await db.SaveChangesAsync();
        });

        var linked = await Json(await member.GetAsync("/api/activities/editorial/activity/1"));
        Assert.Equal(visible, Assert.Single(linked.GetProperty("inheritedFiles").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Empty(linked.GetProperty("files").EnumerateArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PutAsync(path, form)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(path)).StatusCode);
    }

    private static async Task<HttpResponseMessage> UploadFile(HttpClient client, string key, string visibility = "CLUB", string bytes = "%PDF-1.4\n%%EOF")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/activities/1/resources/upload");
        request.Headers.Add("Idempotency-Key", key);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(bytes)); file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "resource.pdf"); form.Add(new StringContent("DOCUMENT"), "kind");
        form.Add(new StringContent("Workshop handout"), "title"); form.Add(new StringContent(visibility), "visibility");
        request.Content = form; return await client.SendAsync(request);
    }

    [Fact]
    public async Task UploadPersistsPrivateBytesChecksLiveAuthorityAndDetachRemovesContent()
    {
        await using var f = await Fixture.Create(); using var manager = f.Client(200); using var member = f.Client(100); using var visitor = f.Client(101);
        var response = await UploadFile(manager, "upload-one"); Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var saved = await Json(response); var url = saved.GetProperty("url").GetString()!;
        Assert.Equal("DOCUMENT", saved.GetProperty("kind").GetString());
        Assert.Equal(saved.GetRawText(), (await Json(await UploadFile(manager, "upload-one"))).GetRawText());
        Assert.Equal("%PDF-1.4\n%%EOF", await member.GetStringAsync(url));
        Assert.Equal(HttpStatusCode.Forbidden, (await visitor.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(url.Replace("/1/", "/2/"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadFile(manager, "bad-signature", bytes: "<html>fake.pdf</html>")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadFile(manager, "active-pdf", bytes: "%PDF-1.4 /JavaScript")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await UploadFile(visitor, "visitor-upload")).StatusCode);
        var id = saved.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await Send(manager, HttpMethod.Delete, $"/api/activities/1/resources/{id}", new { expectedVersion = saved.GetProperty("version").GetGuid(), reason = "Outdated document" }, "remove-file")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(url)).StatusCode);
        await f.Db(async db =>
        {
            Assert.Empty(await db.Set<ActivityResourceFile>().ToListAsync());
            Assert.Equal(2, await db.Set<ActivityResourceAudit>().CountAsync(x => x.ResourceId == id));
        });
    }

    [Fact]
    public async Task PublicFileStillRequiresVisibleActivityAndLiveAccount()
    {
        await using var f = await Fixture.Create(); using var manager = f.Client(200); using var visitor = f.Client(101);
        var row = await Json(await UploadFile(manager, "public-file", "PUBLIC"));
        var url = row.GetProperty("url").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync(url)).StatusCode);
        f.AuthorityAvailable = false;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await visitor.GetAsync(url)).StatusCode);
    }
}
