using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ActivityService.Data;
using ActivityService.Endpoints;
using ActivityService.Models;
using AdminService.Data;
using AdminService.Endpoints;
using AdminService.Security;
using AuthService.Contracts;
using AuthService.Data;
using AuthService.Endpoints;
using AuthService.Extensions;
using AuthService.Models;
using AuthService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Experience;
using ClubService.Data;
using ClubService.Endpoints;
using ClubService.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Backend.StabilizationTests;

public sealed class BugFixRegressionTests
{
    private const string SigningKey = "regression-test-signing-key-at-least-32-chars";

    [Fact]
    public async Task Clubs_GetAllClubs_ScopesNonSuperAdminToOwnCampusAndGlobal_AndSupportsVietnameseSearch()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "ClubReportHub",
            ["Jwt:Audience"] = "ClubReportHub.Client",
            ["Jwt:SigningKey"] = SigningKey
        });
        var clubDbName = $"club-scope-{Guid.NewGuid():N}";
        builder.Services.AddDbContext<ClubDbContext>(o => o.UseInMemoryDatabase(clubDbName));
        builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapClubEndpoints();

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ClubDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Clubs.AddRange(
                new Club
                {
                    Code = "FU-BOOK",
                    Name = "Câu lạc bộ Đọc sách Hà Nội",
                    CampusCode = CampusCodes.Hanoi,
                    Category = "Academic",
                    IsActive = true
                },
                new Club
                {
                    Code = "FU-TECH-HCM",
                    Name = "Câu lạc bộ Công nghệ Sài Gòn",
                    CampusCode = CampusCodes.HoChiMinh,
                    Category = "Technology",
                    IsActive = true
                },
                new Club
                {
                    Code = "FU-GLOBAL",
                    Name = "Câu lạc bộ Kết nối Toàn cầu",
                    CampusCode = CampusCodes.Global,
                    Category = "Community",
                    IsActive = true
                });
            await db.SaveChangesAsync();
        }

        await app.StartAsync();

        using var hanStudent = CreateAuthorizedClient(app, 10, AuthRoles.ClubMember, CampusCodes.Hanoi);
        var hanClubs = await hanStudent.GetFromJsonAsync<JsonElement>("/api/clubs");
        var hanCodes = hanClubs.EnumerateArray().Select(c => c.GetProperty("code").GetString()).ToArray();
        Assert.Contains("FU-BOOK", hanCodes);
        Assert.Contains("FU-GLOBAL", hanCodes);
        Assert.DoesNotContain("FU-TECH-HCM", hanCodes);

        var crossCampusQuery = await hanStudent.GetFromJsonAsync<JsonElement>("/api/clubs?campus=HCM");
        Assert.Empty(crossCampusQuery.EnumerateArray());

        using var hanCtsv = CreateAuthorizedClient(app, 20, AuthRoles.StudentAffairsAdmin, CampusCodes.Hanoi);
        var ctsvClubs = await hanCtsv.GetFromJsonAsync<JsonElement>("/api/clubs");
        var ctsvCodes = ctsvClubs.EnumerateArray().Select(c => c.GetProperty("code").GetString()).ToArray();
        Assert.Contains("FU-BOOK", ctsvCodes);
        Assert.DoesNotContain("FU-TECH-HCM", ctsvCodes);

        using var superAdmin = CreateAuthorizedClient(app, 1, AuthRoles.Admin, CampusCodes.Global);
        var allClubs = await superAdmin.GetFromJsonAsync<JsonElement>("/api/clubs");
        Assert.Equal(3, allClubs.GetArrayLength());

        var viSearch = await hanStudent.GetFromJsonAsync<JsonElement>("/api/clubs?search=doc sach");
        var searchCodes = viSearch.EnumerateArray().Select(c => c.GetProperty("code").GetString()).ToArray();
        Assert.Equal("FU-BOOK", Assert.Single(searchCodes));
    }

    [Fact]
    public async Task Activities_StudentFeed_SupportsVietnameseDiacriticInsensitiveSearch()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "ClubReportHub",
            ["Jwt:Audience"] = "ClubReportHub.Client",
            ["Jwt:SigningKey"] = SigningKey,
            ["Security:InternalWorkflowToken"] = "test-internal-token"
        });
        var activityDbName = $"activity-vi-{Guid.NewGuid():N}";
        builder.Services.AddDbContext<ActivityDbContext>(o => o.UseInMemoryDatabase(activityDbName));
        builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);
        builder.Services.AddAuthorization(o => o.AddPolicy(AuthPolicies.BusinessAccess, p => p.RequireAuthenticatedUser()));
        builder.Services.AddSingleton(new CurrentUserProfileClient(
            CreateFakeHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new[]
                {
                    new InternalUserProfile(104, "Sinh viên FPTU", "student@fpt.edu.vn", CampusCodes.Hanoi, true, false, null)
                })
            }),
            builder.Configuration));
        builder.Services.AddSingleton(new ClubExperienceAuthorityClient(
            CreateFakeHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new StudentClubScope(
                    [new(1, "FU-BOOK", "Club 1", "Academic", CampusCodes.Hanoi, false, false, null, Guid.NewGuid(), null)],
                    DateTimeOffset.UtcNow,
                    "TEST_SCOPE"))
            }),
            builder.Configuration));

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapStudentActivityEndpoints();

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ActivityDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Activities.AddRange(
                CreatePublishedActivity("Hội thảo Định hướng Nghề nghiệp"),
                CreatePublishedActivity("Workshop Kỹ năng Lãnh đạo"));
            await db.SaveChangesAsync();
        }

        await app.StartAsync();

        using var client = CreateAuthorizedClient(app, 104, AuthRoles.ClubMember, CampusCodes.Hanoi);
        var response = await client.GetFromJsonAsync<JsonElement>("/api/v2/activities/feed?search=dinh huong nghe nghiep");
        Assert.Equal(1, response.GetProperty("totalItems").GetInt32());
        Assert.Equal(
            "Hội thảo Định hướng Nghề nghiệp",
            response.GetProperty("items")[0].GetProperty("title").GetString());
    }

    [Fact]
    public async Task Users_CreateUser_AcceptsStudentAffairsAdminAndFrontendAlias()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Data Source=:memory:",
            ["Jwt:Issuer"] = "ClubReportHub",
            ["Jwt:Audience"] = "ClubReportHub.Client",
            ["Jwt:SigningKey"] = SigningKey,
            ["Jwt:ExpirationMinutes"] = "30"
        });
        builder.Services.AddAuthServices(builder.Configuration, builder.Environment);
        builder.Services.AddClubAccessClient(builder.Configuration);
        var descriptor = builder.Services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<AuthDbContext>));
        if (descriptor is not null)
        {
            builder.Services.Remove(descriptor);
        }
        builder.Services.AddDbContext<AuthDbContext>(o => o.UseSqlite(connection));

        await using var app = builder.Build();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapUserEndpoints();
        await app.StartAsync();

        int adminId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
            await db.Database.EnsureCreatedAsync();

            var adminRole = new Role { Name = AuthRoles.Admin };
            db.Roles.AddRange(
                adminRole,
                new Role { Name = AuthRoles.StudentAffairsAdmin },
                new Role { Name = AuthRoles.ClubManager },
                new Role { Name = AuthRoles.ClubMember });
            var adminUser = new User
            {
                Username = "superadmin",
                FullName = "Super Admin",
                Email = "superadmin@fpt.edu.vn",
                CampusCode = CampusCodes.Global,
                IsActive = true,
                IsLocked = false,
                SecurityVersion = 1
            };
            db.Users.Add(adminUser);
            await db.SaveChangesAsync();

            db.UserRoles.Add(new UserRole { UserId = adminUser.Id, RoleId = adminRole.Id });
            await db.SaveChangesAsync();
            adminId = adminUser.Id;
        }

        var tokenFactory = app.Services.GetRequiredService<JwtTokenFactory>();
        var adminToken = tokenFactory.CreateToken(
            adminId, "superadmin", "Super Admin", [AuthRoles.Admin], securityVersion: 1, campusCode: CampusCodes.Global).AccessToken;

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var canonicalResponse = await client.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequest("ctsv.dan", "CTSV Đà Nẵng", "ctsv.dan@fpt.edu.vn", [AuthRoles.StudentAffairsAdmin], CampusCodes.Danang));
        Assert.Equal(HttpStatusCode.Created, canonicalResponse.StatusCode);

        var aliasResponse = await client.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequest("ctsv.hcm", "CTSV HCM", "ctsv.hcm@fpt.edu.vn", ["STUDENT_AFFAIR"], CampusCodes.HoChiMinh));
        Assert.Equal(HttpStatusCode.Created, aliasResponse.StatusCode);
        var aliasPayload = await aliasResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(
            AuthRoles.StudentAffairsAdmin,
            aliasPayload.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));

        var invalidResponse = await client.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequest("bad.role", "Bad Role", "bad.role@fpt.edu.vn", ["UNKNOWN_ROLE"], CampusCodes.Hanoi));
        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
        var errorBody = await invalidResponse.Content.ReadAsStringAsync();
        Assert.Contains(AuthRoles.StudentAffairsAdmin, errorBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcademicCalendar_ResolvesCanonicalFall2026WithoutExplicitAliasesConfig()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "ClubReportHub",
            ["Jwt:Audience"] = "ClubReportHub.Client",
            ["Jwt:SigningKey"] = SigningKey,
            ["Security:InternalWorkflowToken"] = "test-internal-token"
        });
        var adminDbName = $"calendar-fallback-{Guid.NewGuid():N}";
        builder.Services.AddDbContext<AdminDbContext>(o => o.UseInMemoryDatabase(adminDbName));
        builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);
        builder.Services.AddAuthorization(o =>
        {
            o.AddPolicy(AdminPolicies.AnyActor, p => p.RequireAuthenticatedUser());
            o.AddPolicy(AdminPolicies.BackofficeUser, p => p.RequireRole(AuthRoles.Admin, AuthRoles.StudentAffairsAdmin));
        });
        builder.Services.AddSingleton(new CurrentUserProfileClient(
            CreateFakeHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new[]
                {
                    new InternalUserProfile(202, "CTSV HAN", "ctsv.han@fpt.edu.vn", CampusCodes.Hanoi, true, false, null)
                })
            }),
            builder.Configuration));

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapAcademicCalendarEndpoints();

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
            await db.Database.EnsureCreatedAsync();

            var semester = new Semester
            {
                Id = Guid.Parse("8072fbd0-b4c1-4da8-897d-ccbffcee108d"),
                SemesterCode = "FALL2026",
                StartDate = new DateTimeOffset(2026, 8, 30, 0, 0, 0, TimeSpan.Zero),
                EndDate = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
                IsActive = true
            };
            db.Semesters.Add(semester);
            db.Set<AcademicCalendarConfiguration>().Add(new AcademicCalendarConfiguration
            {
                SemesterId = semester.Id,
                CampusCode = CampusCodes.Hanoi,
                TermStartDate = "2026-08-30",
                Block10StartDate = "2026-08-31",
                Block3StartDate = "2026-11-09",
                Version = Guid.NewGuid(),
                UpdatedByUserId = 202,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        await app.StartAsync();

        using var client = CreateAuthorizedClient(app, 202, AuthRoles.StudentAffairsAdmin, CampusCodes.Hanoi);
        var response = await client.GetAsync("/api/academic-calendar/2026/FA");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var calendar = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("AVAILABLE", calendar.GetProperty("availability").GetString());
        Assert.Equal("2026-08-30", calendar.GetProperty("termStartDate").GetString());

        var unconfiguredResponse = await client.GetAsync("/api/academic-calendar/2099/FA");
        Assert.Equal(HttpStatusCode.NotFound, unconfiguredResponse.StatusCode);
    }

    private static HttpClient CreateAuthorizedClient(WebApplication app, int userId, string role, string campusCode)
    {
        var tokenFactory = new JwtTokenFactory(Options.Create(new JwtOptions
        {
            Issuer = "ClubReportHub",
            Audience = "ClubReportHub.Client",
            SigningKey = SigningKey,
            ExpirationMinutes = 30
        }));

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            tokenFactory.CreateToken(userId, $"user{userId}", $"User {userId}", [role], securityVersion: 1, campusCode: campusCode).AccessToken);
        return client;
    }

    private static HttpClient CreateFakeHttpClient(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        new(new DelegateHttpHandler(responder)) { BaseAddress = new Uri("http://test-upstream.invalid/") };

    private static ClubActivity CreatePublishedActivity(string title) => new()
    {
        ClubId = 1,
        ClubName = "Club 1",
        Title = title,
        Description = "Mô tả hoạt động sinh viên",
        Location = "Hòa Lạc",
        PublicationStatus = "PUBLISHED",
        DiscoveryVisibility = "CAMPUS_PUBLIC",
        IsInternal = false,
        Eligibility = "CAMPUS_PUBLIC",
        SemesterId = "FA26",
        PillarWeightsJson = "[{\"pillar\":\"Academic\",\"weight\":1}]",
        RegistrationOpensAt = DateTimeOffset.UtcNow.AddDays(-1),
        RegistrationClosesAt = DateTimeOffset.UtcNow.AddDays(1),
        StartTimeUtc = DateTimeOffset.UtcNow.AddDays(2),
        EndTimeUtc = DateTimeOffset.UtcNow.AddDays(2).AddHours(1),
        Capacity = 100
    };

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
