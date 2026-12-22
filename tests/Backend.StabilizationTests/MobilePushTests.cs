using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClubReportHub.Shared.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NotificationService.Data;
using NotificationService.Endpoints;
using NotificationService.Models;
using NotificationService.Push;

namespace Backend.StabilizationTests;

public sealed partial class CrossServiceWorkflowAuthorizationTests
{
    [Fact]
    public async Task MobilePushTokenFollowsInstallationAndOldAccountCannotRevokeIt()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MobilePush:Enabled"] = "true",
            ["Jwt:Issuer"] = "ClubReportHub",
            ["Jwt:Audience"] = "ClubReportHub.Client",
            ["Jwt:SigningKey"] = SigningKey,
        });
        builder.Services.AddDbContext<NotificationDbContext>(options => options.UseSqlite(connection));
        builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);
        builder.Services.AddSingleton(CreateClubAccessClient([]));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapNotificationEndpoints();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
        await db.Database.EnsureCreatedAsync();
        await app.StartAsync();

        using var first = CreateAdminContractClient(app, 100, AuthRoles.ClubMember);
        using var second = CreateAdminContractClient(app, 101, AuthRoles.ClubMember);
        using var anonymous = app.GetTestClient();
        var id = Guid.NewGuid();
        var path = $"/api/notifications/mobile-devices/{id}";
        var payload = new { token = "ExpoPushToken[qa-only]" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PutAsJsonAsync(path, payload)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await first.PutAsJsonAsync(path, new { token = "invalid" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await first.PutAsJsonAsync(path, payload)).StatusCode);
        var initial = await db.Set<MobilePushDevice>().AsNoTracking().SingleAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await first.PutAsJsonAsync(path, payload)).StatusCode);
        Assert.Equal(initial.RegistrationId, (await db.Set<MobilePushDevice>().AsNoTracking().SingleAsync()).RegistrationId);
        Assert.Equal(HttpStatusCode.NoContent, (await second.PutAsJsonAsync(path, payload)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await first.DeleteAsync(path)).StatusCode);
        var transferred = await db.Set<MobilePushDevice>().AsNoTracking().SingleAsync();
        Assert.Equal(101, transferred.UserId);
        Assert.Equal(payload.token, transferred.Token);
        Assert.NotEqual(initial.RegistrationId, transferred.RegistrationId);
        Assert.Equal(HttpStatusCode.NoContent, (await second.DeleteAsync(path)).StatusCode);
        Assert.Null((await db.Set<MobilePushDevice>().AsNoTracking().SingleAsync()).Token);
    }

    [Fact]
    public async Task MobilePushDeliversOnlyNewUnreadPersonalNotificationsAndChecksTheReceipt()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<NotificationDbContext>().UseSqlite(connection).Options;
        await using var db = new NotificationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var now = DateTimeOffset.UtcNow;
        db.Add(new MobilePushDevice
        {
            Id = Guid.NewGuid(), UserId = 100, RegistrationId = Guid.NewGuid(), Token = "ExpoPushToken[qa-only]",
            RegisteredAtUtc = now.AddMinutes(-10), ExpiresAtMs = now.AddDays(1).ToUnixTimeMilliseconds(),
        });
        db.Notifications.AddRange(
            new Notification { Id = 1, RecipientUserId = 100, Title = "Private", Message = "Private detail", CreatedAtUtc = now.AddMinutes(-1) },
            new Notification { Id = 2, RecipientUserId = 100, CreatedAtUtc = now.AddMinutes(-20) },
            new Notification { Id = 3, RecipientUserId = 101, CreatedAtUtc = now.AddMinutes(-1) },
            new Notification { Id = 4, RecipientRole = AuthRoles.ClubMember, CreatedAtUtc = now.AddMinutes(-1) },
            new Notification { Id = 5, RecipientUserId = 100, CreatedAtUtc = now.AddMinutes(-1) });
        db.NotificationReadReceipts.Add(new NotificationReadReceipt { UserId = 100, NotificationId = 5 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var transport = new PushTransport();
        using var http = new HttpClient(transport);
        var expo = new ExpoPushClient(http, new ConfigurationBuilder().Build());
        await MobilePushWorker.SendDueAsync(db, expo, now, CancellationToken.None);
        await MobilePushWorker.SendDueAsync(db, expo, now.AddMinutes(1), CancellationToken.None);
        Assert.Single(transport.Payloads);
        var ticket = transport.Payloads[0];
        Assert.Equal(1, ticket.GetProperty("data").GetProperty("notificationId").GetInt32());
        Assert.DoesNotContain("Private", ticket.ToString());
        Assert.Equal("Receipt", (await db.Set<MobilePushDelivery>().AsNoTracking().SingleAsync()).State);
        await MobilePushWorker.SendDueAsync(db, expo, now.AddMinutes(16), CancellationToken.None);
        Assert.Equal(2, transport.Payloads.Count);
        Assert.Equal("Failed", (await db.Set<MobilePushDelivery>().AsNoTracking().SingleAsync()).State);
        Assert.Null((await db.Set<MobilePushDevice>().AsNoTracking().SingleAsync()).Token);
    }

    private sealed class PushTransport : HttpMessageHandler
    {
        internal List<JsonElement> Payloads { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Payloads.Add(document.RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/send", StringComparison.Ordinal)
                    ? """{"data":{"status":"ok","id":"receipt-qa"}}"""
                    : """{"data":{"receipt-qa":{"status":"error","details":{"error":"DeviceNotRegistered"}}}}"""),
            };
        }
    }
}
