using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AdminService.Data;
using AdminService.Security;
using AuthService.Data;
using AuthService.Contracts;
using AuthService.Extensions;
using AuthService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Experience;
using ClubReportHub.Shared.Rosters;
using ClubReportHub.Shared.Profiles;
using ClubService.Data;
using ClubService.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using AdminRosterEndpoints = AdminService.Endpoints.SemesterRosterEndpoints;
using AuthProfiles = AuthService.Endpoints.CanonicalProfileEndpoints;
using AuthRosterEndpoints = AuthService.Endpoints.SchoolAccountEndpoints;
using ClubEligible = ClubService.Endpoints.ClubRosterEligibilityEndpoints;
using ClubMembers = ClubService.Endpoints.MemberManagementEndpoints;
using ClubJoins = ClubService.Endpoints.MembershipEndpoints;

namespace Backend.StabilizationTests;

public sealed class SemesterRosterContractTests
{
    [Fact]
    public async Task RolloverSourceRequiresTwoCommittedConsecutiveRostersAndNeverCreatesAnImplicitCarryForward()
    {
        await using var f = await Fixture.Create(); using var staff = f.Admin();
        var previous = new Semester { SemesterCode = "SUMMER2025", StartDate = new(2025, 5, 1, 0, 0, 0, TimeSpan.Zero), EndDate = new(2025, 8, 31, 0, 0, 0, TimeSpan.Zero), IsActive = false };
        var current = new Semester { SemesterCode = "FALL2025", StartDate = new(2025, 9, 1, 0, 0, 0, TimeSpan.Zero), EndDate = new(2025, 12, 31, 0, 0, 0, TimeSpan.Zero), IsActive = true };
        async Task SeedRoster(AdminDbContext db, Semester semester, int activeUser)
        {
            var header = new SemesterRoster { SemesterId = semester.Id, CampusCode = "HAN" };
            var revision = new SemesterRosterRevision { RosterId = header.Id, Source = "IMPORT", ActorId = 900, ImportedAt = f.Clock.Utc };
            header.RevisionId = revision.Id; header.Version = revision.Version; db.AddRange(header, revision);
            db.Add(new SemesterRosterRow { RevisionId = revision.Id, UserId = activeUser, Email = activeUser + "@fpt.edu.vn", StudentCode = "SE" + activeUser, CampusCode = "HAN", Active = true });
            await db.SaveChangesAsync();
        }
        await f.AdminDb(async db => { db.Semesters.AddRange(previous, current); await db.SaveChangesAsync(); await SeedRoster(db, previous, 100); });
        var path = $"/api/internal/semester-roster/rollover-source?fromSemesterId={previous.Id}&toSemesterId=FALL2025&campusCode=HAN";
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync(path)).StatusCode);
        staff.DefaultRequestHeaders.Add("X-Internal-Workflow-Token", Secret);
        Assert.Equal(HttpStatusCode.Conflict, (await staff.GetAsync(path)).StatusCode);
        await f.AdminDb(async db => { Assert.False(await db.Set<SemesterRoster>().AnyAsync(x => x.SemesterId == current.Id)); await SeedRoster(db, current, 101); });
        var proof = await staff.GetFromJsonAsync<RolloverRosterPair>(path);
        Assert.Equal("SUMMER2025", proof!.Previous.SemesterId); Assert.Equal("FALL2025", proof.Current.SemesterId);
        Assert.Equal(100, Assert.Single(proof.Previous.ActiveUserIds)); Assert.Equal(101, Assert.Single(proof.Current.ActiveUserIds));
        await f.AdminDb(async db => { db.Semesters.Add(new Semester { SemesterCode = "INTERMEDIATE2025", StartDate = new(2025, 7, 1, 0, 0, 0, TimeSpan.Zero) }); await db.SaveChangesAsync(); });
        Assert.Equal(HttpStatusCode.Conflict, (await staff.GetAsync(path)).StatusCode);
        await f.AdminDb(async db => Assert.Equal(2, await db.Set<SemesterRoster>().CountAsync(x => x.SemesterId == previous.Id || x.SemesterId == current.Id)));
    }

    [Fact]
    public async Task AcademicSelf_UsesCurrentRosterEmailIdentityAndDoesNotInventMajorOrYear()
    {
        await using var f = await Fixture.Create(); using var admin = f.Admin(); using var student = f.Client(f.AuthApp, 100, AuthRoles.ClubMember);
        var before = await Json(await student.GetAsync("/api/users/me/profile")); Assert.Equal("ROSTER_UNAVAILABLE", before.GetProperty("academic").GetProperty("availability").GetString());
        await f.Import(admin, "FALL2026", Guid.Empty, [Row()]);
        var profile = await Json(await student.GetAsync("/api/users/me/profile?userId=101")); var academic = profile.GetProperty("academic");
        Assert.Equal(100, profile.GetProperty("userId").GetInt32()); Assert.Equal("SE100", academic.GetProperty("studentCode").GetString());
        Assert.Equal("AVAILABLE", academic.GetProperty("availability").GetString()); Assert.Equal("FALL2026", academic.GetProperty("semesterId").GetString());
        Assert.Equal(JsonValueKind.Null, academic.GetProperty("major").ValueKind); Assert.Equal(JsonValueKind.Null, academic.GetProperty("year").ValueKind);
        Assert.Equal("NO_AUTHORITATIVE_SOURCE", academic.GetProperty("majorAvailability").GetString());
        Assert.DoesNotContain(profile.GetProperty("editableFields").EnumerateArray(), x => x.GetString()!.Contains("studentCode", StringComparison.Ordinal));
        using var other = f.Client(f.AuthApp, 101, AuthRoles.ClubMember);
        var own = await Json(await other.GetAsync("/api/users/me/profile")); Assert.Equal("NOT_IN_ROSTER", own.GetProperty("academic").GetProperty("availability").GetString());
        Assert.Equal(JsonValueKind.Null, own.GetProperty("academic").GetProperty("studentCode").ValueKind);
    }

    [Fact]
    public async Task AcademicSelf_IdentityChangeAndAmbiguousSemesterNeverReuseOldCode()
    {
        await using var f = await Fixture.Create(); using var admin = f.Admin(); using var student = f.Client(f.AuthApp, 100, AuthRoles.ClubMember);
        await f.Import(admin, "FALL2026", Guid.Empty, [Row()]);
        await f.AuthDb(async db => { (await db.Users.SingleAsync(x => x.Id == 100)).Email = "changed@fpt.edu.vn"; await db.SaveChangesAsync(); });
        var value = await Json(await student.GetAsync("/api/users/me/profile")); Assert.Equal("IDENTITY_CHANGED", value.GetProperty("academic").GetProperty("availability").GetString());
        Assert.Equal(JsonValueKind.Null, value.GetProperty("academic").GetProperty("studentCode").ValueKind);
        await f.AdminDb(async db => { (await db.Semesters.SingleAsync(x => x.SemesterCode == "SUMMER2026")).IsActive = true; await db.SaveChangesAsync(); });
        value = await Json(await student.GetAsync("/api/users/me/profile")); Assert.Equal("SEMESTER_AMBIGUOUS", value.GetProperty("academic").GetProperty("availability").GetString());
    }

    [Fact]
    public async Task AcademicSelf_DependencyFailurePreservesCanonicalTextAndInternalProjectionStaysMinimal()
    {
        await using var f = await Fixture.Create(); using var student = f.Client(f.AuthApp, 100, AuthRoles.ClubMember);
        var request = new HttpRequestMessage(HttpMethod.Patch, "/api/users/me/profile") { Content = JsonContent.Create(new { expectedVersion = Guid.Empty, profile = new { headline = "Own headline" } }) };
        Assert.Equal(HttpStatusCode.OK, (await student.SendAsync(request)).StatusCode);
        f.AdminApp.Configuration["Security:InternalWorkflowToken"] = "calendar-side-mismatch";
        var response = await student.GetAsync("/api/users/me/profile"); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var value = await Json(response); Assert.Equal("Own headline", value.GetProperty("profile").GetProperty("headline").GetString());
        Assert.Equal("AUTHORITY_UNAVAILABLE", value.GetProperty("academic").GetProperty("availability").GetString());
        using var internalClient = f.AuthApp.GetTestClient(); internalClient.DefaultRequestHeaders.Add("X-Internal-Workflow-Token", Secret);
        value = await Json(await internalClient.PostAsJsonAsync("/api/internal/experience/user-profiles", new[] { 100 }));
        Assert.False(value[0].GetProperty("profile").TryGetProperty("academic", out _));
    }

    private const string Key = "SemesterRosterTests-Only-Long-Signing-Key-2026-Not-Production";
    private const string Secret = "semester-test-internal-only";
    private static readonly DateTimeOffset Instant = new(2026, 10, 22, 8, 0, 0, TimeSpan.Zero);
    private static object Row(int userId = 100, string status = "ACTIVE", string campus = CampusCodes.Hanoi) => new
    { email = $"student{userId}@fpt.edu.vn", studentCode = "SE" + userId, campusCode = campus, status, userId };

    [Fact]
    public async Task Roster_PreviewCommitUsesCanonicalEmailKeepsAccountsAndHistoryAndReplaysOneRevision()
    {
        await using var f = await Fixture.Create(); using var admin = f.Admin();
        var empty = await Json(await admin.GetAsync("/api/v1/semesters/FALL2026/student-roster"));
        Assert.Equal("ROSTER_UNAVAILABLE", empty.GetProperty("availability").GetString());
        var preview = await f.Preview(admin, "FALL2026", Guid.Empty, [Row(), Row(101, "INACTIVE")]);
        Assert.True(preview.GetProperty("canCommit").GetBoolean());
        await f.AdminDb(async db => Assert.Empty(await db.Set<SemesterRoster>().ToArrayAsync()));
        var importId = preview.GetProperty("importId").GetGuid();
        var committed = await Post(admin, $"/api/v1/semesters/FALL2026/roster-imports/{importId}/commit", new { expectedRosterVersion = Guid.Empty }, "commit");
        Assert.Equal(HttpStatusCode.OK, committed.StatusCode); var receipt = await Json(committed);
        Assert.Equal(1, receipt.GetProperty("activeCount").GetInt32());
        Assert.Equal(receipt.GetProperty("revisionId").GetGuid(), (await Json(await Post(admin, $"/api/v1/semesters/FALL2026/roster-imports/{importId}/commit", new { expectedRosterVersion = Guid.Empty }, "commit"))).GetProperty("revisionId").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict, (await Post(admin, $"/api/v1/semesters/FALL2026/roster-imports/{importId}/commit", new { expectedRosterVersion = Guid.Empty }, "another")).StatusCode);
        await f.AdminDb(async db =>
        {
            Assert.Single(await db.Set<SemesterRosterRevision>().ToArrayAsync()); Assert.Equal(2, await db.Set<SemesterRosterRow>().CountAsync());
            Assert.Single(await db.OutboxMessages.Where(x => x.Payload.Contains("SEMESTER_ROSTER_IMPORTED")).ToArrayAsync());
        });
        await f.AuthDb(async db => Assert.Equal(9, await db.Users.CountAsync()));
        using var manager = f.Manager();
        var eligible = await Json(await manager.GetAsync("/api/clubs/1/eligible-members?semesterId=FALL2026&search=Student&pageSize=1"));
        Assert.Equal(1, eligible.GetProperty("totalItems").GetInt32());
        Assert.Equal(100, eligible.GetProperty("items")[0].GetProperty("userId").GetInt32());
        Assert.False(eligible.GetProperty("items")[0].TryGetProperty("email", out _));
        await f.ClubDb(async db => Assert.Empty(await db.ClubMemberships.ToArrayAsync()));
    }

    [Fact]
    public async Task Roster_ClubInvitationSearchMatchesVietnameseNameEmailAndStudentCode()
    {
        await using var f = await Fixture.Create();
        using var admin = f.Admin();
        using var manager = f.Manager();
        const string fullName = "Nguyễn Đặng Ánh";
        await f.AuthDb(async db =>
        {
            (await db.Users.SingleAsync(x => x.Id == 100)).FullName = fullName;
            await db.SaveChangesAsync();
        });
        await f.Import(admin, "FALL2026", Guid.Empty, [Row(), Row(101, "INACTIVE")]);
        const string path = "/api/clubs/1/eligible-members?semesterId=FALL2026&search=";
        foreach (var search in new[] { "NGUYEN DANG", "Đặng Ánh", fullName.Normalize(System.Text.NormalizationForm.FormD),
            "STUDENT100@FPT.EDU.VN", "SE100" })
        {
            var result = await Json(await manager.GetAsync(path + Uri.EscapeDataString(search)));
            var item = Assert.Single(result.GetProperty("items").EnumerateArray());
            Assert.Equal(100, item.GetProperty("userId").GetInt32());
            Assert.Equal(fullName, item.GetProperty("fullName").GetString());
            Assert.False(item.TryGetProperty("email", out _));
        }
        var inactive = await Json(await manager.GetAsync(path + Uri.EscapeDataString("student101@fpt.edu.vn")));
        Assert.Empty(inactive.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task RosterCsv_CountsAdditionsUpdatesOmissionsAndUnchangedAgainstLatestRevision()
    {
        await using var fixture = await Fixture.Create();
        using var staff = fixture.Admin();
        const string path = "/api/v1/semesters/FALL2026/roster-imports";
        var current = await fixture.Import(staff, "FALL2026", Guid.Empty, [Row(), Row(101), Row(102, "INACTIVE")]);
        var version = current.GetProperty("version").GetGuid();

        async Task<JsonElement> PreviewCsv(Guid expectedVersion, string content)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("replace"), "mode");
            form.Add(new StringContent(expectedVersion.ToString()), "expectedRosterVersion");
            form.Add(new StringContent("email,studentCode,campusCode,status\r\n" + content), "file", "students.csv");
            var response = await staff.PostAsync(path + "/preview", form);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await Json(response);
        }

        var same = await PreviewCsv(version, "student102@fpt.edu.vn,SE102,HAN,INACTIVE\r\n" +
            "student101@fpt.edu.vn,SE101,HAN,ACTIVE\r\nSTUDENT100@FPT.EDU.VN, se100 ,HAN,ACTIVE\r\n");
        Assert.True(same.GetProperty("canCommit").GetBoolean());
        Assert.Equal(0, same.GetProperty("additions").GetInt32());
        Assert.Equal(0, same.GetProperty("updates").GetInt32());
        Assert.Equal(0, same.GetProperty("omissions").GetInt32());
        Assert.Equal(3, same.GetProperty("unchanged").GetInt32());

        const string changed = "student100@fpt.edu.vn,SE100,HAN,INACTIVE\r\n" +
            "student101@fpt.edu.vn,SE101,HAN,ACTIVE\r\nstudent200@fpt.edu.vn,SE200,HAN,ACTIVE\r\n" +
            "new.student@fpt.edu.vn,HE999128,HAN,ACTIVE\r\n";
        var preview = await PreviewCsv(version, changed);
        Assert.True(preview.GetProperty("canCommit").GetBoolean());
        Assert.Equal(4, preview.GetProperty("rowCount").GetInt32());
        Assert.Equal(2, preview.GetProperty("additions").GetInt32());
        Assert.Equal(1, preview.GetProperty("updates").GetInt32());
        Assert.Equal(1, preview.GetProperty("omissions").GetInt32());
        Assert.Equal(1, preview.GetProperty("unchanged").GetInt32());
        Assert.Equal(1, preview.GetProperty("newAccounts").GetInt32());

        var committed = await Post(staff, path + "/" + preview.GetProperty("importId").GetGuid() + "/commit",
            new { expectedRosterVersion = version }, "counts-check");
        Assert.Equal(HttpStatusCode.OK, committed.StatusCode);
        var receipt = await Json(committed);
        var repeated = await PreviewCsv(receipt.GetProperty("version").GetGuid(), changed);
        Assert.Equal(0, repeated.GetProperty("additions").GetInt32());
        Assert.Equal(0, repeated.GetProperty("updates").GetInt32());
        Assert.Equal(0, repeated.GetProperty("omissions").GetInt32());
        Assert.Equal(4, repeated.GetProperty("unchanged").GetInt32());
        await fixture.AuthDb(async db => Assert.True(await db.Users.AnyAsync(x => x.Id == 102)));
    }

    [Fact]
    public async Task RosterCsv_ProvisionsNewSchoolAccountAtCommitAndControlsGoogleLoginAndRenewal()
    {
        await using var f = await Fixture.Create();
        using var staff = f.Admin();
        using var auth = f.AuthApp.GetTestClient();
        const string email = "new.student@fpt.edu.vn";
        const string path = "/api/v1/semesters/FALL2026/roster-imports";
        Task<HttpResponseMessage> SignIn(string address) =>
            auth.PostAsJsonAsync("/api/auth/google", new { credential = address });

        using var csv = new MultipartFormDataContent();
        csv.Add(new StringContent("replace"), "mode");
        csv.Add(new StringContent(Guid.Empty.ToString()), "expectedRosterVersion");
        csv.Add(new StringContent("email,studentCode,campusCode,status\r\n" +
            "student100@fpt.edu.vn,SE100,HAN,ACTIVE\r\n" + email + ",HE999128,HAN,ACTIVE\r\n"), "file", "students.csv");
        var preview = await Json(await staff.PostAsync(path + "/preview", csv));
        Assert.True(preview.GetProperty("canCommit").GetBoolean());
        Assert.Equal(1, preview.GetProperty("newAccounts").GetInt32());
        await f.AuthDb(async db => Assert.False(await db.Users.AnyAsync(u => u.Email == email)));
        Assert.Equal(HttpStatusCode.Forbidden, (await SignIn(email)).StatusCode);

        var commitPath = path + "/" + preview.GetProperty("importId").GetGuid() + "/commit";
        var commit = await Post(staff, commitPath, new { expectedRosterVersion = Guid.Empty }, "new-account");
        Assert.Equal(HttpStatusCode.OK, commit.StatusCode);
        var receipt = await Json(commit);
        var version = receipt.GetProperty("version").GetGuid();
        var replay = await Json(await Post(staff, commitPath, new { expectedRosterVersion = Guid.Empty }, "new-account"));
        Assert.Equal(version, replay.GetProperty("version").GetGuid());
        await f.AuthDb(async db => Assert.Equal(10, await db.Users.CountAsync()));

        auth.DefaultRequestHeaders.Add("Origin", "https://fptux-clubhub-ui.pages.dev");
        var login = await SignIn(email);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var session = (await login.Content.ReadFromJsonAsync<AuthResponse>())!;
        Assert.Contains(AuthRoles.ClubMember, session.User.Roles);
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie")).Split(';')[0];
        auth.DefaultRequestHeaders.Add("Cookie", cookie);
        auth.DefaultRequestHeaders.Add("X-FPTUX-Session", "1");
        Assert.Equal(HttpStatusCode.OK, (await auth.GetAsync("/api/auth/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SignIn("student101@fpt.edu.vn")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignIn("student900@fpt.edu.vn")).StatusCode);

        await f.Import(staff, "FALL2026", version,
            [Row(), new { email, studentCode = "HE999128", campusCode = "HAN", status = "INACTIVE" }]);
        Assert.Equal(HttpStatusCode.Forbidden, (await SignIn(email)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await auth.PostAsJsonAsync("/api/auth/refresh", new { session.RefreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await auth.PostAsync("/api/auth/session", null)).StatusCode);
        await f.AuthDb(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.Email == email);
            Assert.Equal(session.User.Id, user.Id);
            Assert.Null(user.PasswordHash);
        });
    }

    [Fact]
    public async Task RosterManual_AddsOneStudentWithEmailLoginAndReplaysWithoutReplacingRoster()
    {
        await using var f = await Fixture.Create();
        using var staff = f.Admin();
        using var auth = f.AuthApp.GetTestClient();
        const string path = "/api/v1/semesters/FALL2026/student-roster";
        const string email = "minh.anh@fpt.edu.vn";
        var password = Guid.NewGuid().ToString();
        var current = await f.Import(staff, "FALL2026", Guid.Empty, [Row()]);
        var body = new
        {
            email, fullName = "Nguyễn Minh Anh", studentCode = "SE210081",
            initialPassword = password, expectedRosterVersion = current.GetProperty("version").GetGuid()
        };
        var key = Guid.NewGuid().ToString();
        var added = await Post(staff, path, body, key);
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var result = await Json(added);
        Assert.True(result.GetProperty("initialPasswordSet").GetBoolean());
        Assert.DoesNotContain(password, result.GetRawText());
        var userId = result.GetProperty("userId").GetInt32();
        var replay = await Json(await Post(staff, path, body, key));
        Assert.Equal(result.GetProperty("version").GetGuid(), replay.GetProperty("version").GetGuid());
        var roster = await Json(await staff.GetAsync(path));
        Assert.Equal("MANUAL", roster.GetProperty("source").GetString());
        var students = roster.GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(students, row => row.GetProperty("userId").GetInt32() == 100);
        Assert.Contains(students, row => row.GetProperty("userId").GetInt32() == userId
            && row.GetProperty("studentCode").GetString() == "SE210081"
            && !row.GetProperty("canSetInitialPassword").GetBoolean());
        Assert.Equal(2, students.Length);

        var login = await auth.PostAsJsonAsync("/api/auth/email-login", new { email, password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var session = (await login.Content.ReadFromJsonAsync<AuthResponse>())!;
        Assert.Equal(userId, session.User.Id);
        Assert.Contains(AuthRoles.ClubMember, session.User.Roles);
        await f.AuthDb(async db =>
        {
            var account = await db.Users.SingleAsync(x => x.Id == userId);
            Assert.NotNull(account.PasswordHash);
            Assert.NotEqual(password, account.PasswordHash);
        });
        Assert.Equal(HttpStatusCode.Conflict, (await Post(staff, path,
            new { email, body.fullName, body.studentCode, body.initialPassword,
                expectedRosterVersion = result.GetProperty("version").GetGuid() },
            Guid.NewGuid().ToString())).StatusCode);
    }

    [Fact]
    public async Task RosterManual_SetsFirstPasswordForActiveStudentAndPreservesLinkedAndConfiguredAccounts()
    {
        await using var f = await Fixture.Create();
        using var staff = f.Admin();
        using var auth = f.AuthApp.GetTestClient();
        const string rosterPath = "/api/v1/semesters/FALL2026/student-roster";
        string PasswordPath(int id) => $"{rosterPath}/{id}/initial-password";
        await f.Import(staff, "FALL2026", Guid.Empty, [Row(), Row(101)]);
        var sso = await auth.PostAsJsonAsync("/api/auth/google", new { credential = "student101@fpt.edu.vn" });
        Assert.Equal(HttpStatusCode.OK, sso.StatusCode);
        var roster = await Json(await staff.GetAsync(rosterPath));
        var students = roster.GetProperty("items").EnumerateArray().ToArray();
        Assert.True(students.Single(row => row.GetProperty("userId").GetInt32() == 100).GetProperty("canSetInitialPassword").GetBoolean());
        Assert.False(students.Single(row => row.GetProperty("userId").GetInt32() == 101).GetProperty("canSetInitialPassword").GetBoolean());

        var password = Guid.NewGuid().ToString();
        var body = new { initialPassword = password };
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(staff, PasswordPath(100) + "?campusCode=HCM", body,
            Guid.NewGuid().ToString())).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(staff, PasswordPath(101), body, Guid.NewGuid().ToString())).StatusCode);
        var key = Guid.NewGuid().ToString();
        var first = await Post(staff, PasswordPath(100), body, key);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.DoesNotContain(password, (await Json(first)).GetRawText());
        Assert.Equal(HttpStatusCode.OK, (await Post(staff, PasswordPath(100), body, key)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(staff, PasswordPath(100),
            new { initialPassword = Guid.NewGuid().ToString() }, Guid.NewGuid().ToString())).StatusCode);
        var login = await auth.PostAsJsonAsync("/api/auth/email-login", new { email = "student100@fpt.edu.vn", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        await f.AuthDb(async db =>
        {
            var linked = await db.Users.SingleAsync(x => x.Id == 101);
            Assert.NotNull(linked.GoogleSubject);
            Assert.Null(linked.PasswordHash);
        });
    }

    [Fact]
    public async Task RosterCsv_AcceptsPersonalEmailWithSchoolDomainsConfiguredAndProvisionsOnlyOnCommit()
    {
        await using var f = await Fixture.Create();
        using var staff = f.Admin();
        using var csv = new MultipartFormDataContent();
        csv.Add(new StringContent("replace"), "mode");
        csv.Add(new StringContent(Guid.Empty.ToString()), "expectedRosterVersion");
        csv.Add(new StringContent("email,studentCode,campusCode,status\r\nnew.student@gmail.com,HE999128,HAN,ACTIVE\r\n"),
            "file", "students.csv");
        var preview = await Json(await staff.PostAsync("/api/v1/semesters/FALL2026/roster-imports/preview", csv));
        Assert.True(preview.GetProperty("canCommit").GetBoolean());
        Assert.Equal(1, preview.GetProperty("newAccounts").GetInt32());
        await f.AuthDb(async db => Assert.Equal(9, await db.Users.CountAsync()));
        var importId = preview.GetProperty("importId").GetGuid();
        var commit = await Post(staff, $"/api/v1/semesters/FALL2026/roster-imports/{importId}/commit",
            new { expectedRosterVersion = Guid.Empty }, "csv-personal-domain");
        Assert.Equal(HttpStatusCode.OK, commit.StatusCode);
        await f.AuthDb(async db => Assert.Single(await db.Users.Where(x => x.Email == "new.student@gmail.com").ToListAsync()));
    }

    [Fact]
    public async Task Roster_RejectsDuplicateUnknownNonstudentWrongCampusAndLockedRowsWithoutLiveReplacement()
    {
        await using var f = await Fixture.Create(); using var admin = f.Admin();
        var rows = new object[] { Row(), Row(), Row(999), Row(104), Row(105, campus: CampusCodes.HoChiMinh), Row(102), Row(103) };
        var preview = await f.Preview(admin, "FALL2026", Guid.Empty, rows);
        Assert.False(preview.GetProperty("canCommit").GetBoolean());
        Assert.Equal(6, preview.GetProperty("errors").GetArrayLength());
        var import = preview.GetProperty("importId").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await Post(admin, $"/api/v1/semesters/FALL2026/roster-imports/{import}/commit", new { expectedRosterVersion = Guid.Empty }, "bad")).StatusCode);
        await f.AdminDb(async db => Assert.Empty(await db.Set<SemesterRoster>().ToArrayAsync()));
        await f.AuthDb(async db => Assert.Equal(9, await db.Users.CountAsync()));
    }

    [Fact]
    public async Task Roster_CarryForwardRetainsSourceAndExplicitEmptyOverridesIt()
    {
        await using var f = await Fixture.Create(); using var admin = f.Admin();
        await f.Import(admin, "SUMMER2026", Guid.Empty, [Row()]);
        var inherited = await Json(await admin.GetAsync("/api/v1/semesters/FALL2026/student-roster"));
        Assert.Equal("CARRY_FORWARD", inherited.GetProperty("source").GetString());
        Assert.Single(inherited.GetProperty("items").EnumerateArray());
        var source = inherited.GetProperty("sourceRevisionId").GetGuid();
        Assert.NotEqual(Guid.Empty, source);
        await f.Import(admin, "FALL2026", inherited.GetProperty("version").GetGuid(), []);
        var read = await Json(await admin.GetAsync("/api/v1/semesters/FALL2026/student-roster"));
        Assert.Equal("IMPORT", read.GetProperty("source").GetString()); Assert.Empty(read.GetProperty("items").EnumerateArray());
        var next = await Json(await admin.GetAsync("/api/v1/semesters/SPRING2027/student-roster"));
        Assert.Equal("CARRY_FORWARD", next.GetProperty("source").GetString()); Assert.Empty(next.GetProperty("items").EnumerateArray());
        Assert.Equal(next.GetProperty("version").GetGuid(), (await Json(await admin.GetAsync("/api/v1/semesters/SPRING2027/student-roster"))).GetProperty("version").GetGuid());
    }

    [Fact]
    public async Task Roster_StaleExpiredAndIdentityChangedPreviewsCannotCommit()
    {
        await using var f = await Fixture.Create(); using var admin = f.Admin();
        var one = await f.Preview(admin, "FALL2026", Guid.Empty, [Row()]);
        var two = await f.Preview(admin, "FALL2026", Guid.Empty, [Row(101)]);
        Assert.Equal(HttpStatusCode.OK, (await Post(admin, $"/api/v1/semesters/FALL2026/roster-imports/{one.GetProperty("importId").GetGuid()}/commit", new { expectedRosterVersion = Guid.Empty }, "one")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(admin, $"/api/v1/semesters/FALL2026/roster-imports/{two.GetProperty("importId").GetGuid()}/commit", new { expectedRosterVersion = Guid.Empty }, "two")).StatusCode);
        var current = await Json(await admin.GetAsync("/api/v1/semesters/FALL2026/student-roster")); var version = current.GetProperty("version").GetGuid();
        var expired = await f.Preview(admin, "FALL2026", version, [Row()]); f.Clock.Utc = Instant.AddHours(2);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(admin, $"/api/v1/semesters/FALL2026/roster-imports/{expired.GetProperty("importId").GetGuid()}/commit", new { expectedRosterVersion = version }, "expired")).StatusCode);
        var changed = await f.Preview(admin, "FALL2026", version, [Row()]);
        await f.AuthDb(async db => { (await db.Users.SingleAsync(x => x.Id == 100)).IsLocked = true; await db.SaveChangesAsync(); });
        Assert.Equal(HttpStatusCode.Conflict, (await Post(admin, $"/api/v1/semesters/FALL2026/roster-imports/{changed.GetProperty("importId").GetGuid()}/commit", new { expectedRosterVersion = version }, "changed")).StatusCode);
        await f.AdminDb(async db => Assert.Single(await db.Set<SemesterRosterRevision>().ToArrayAsync()));
    }

    [Fact]
    public async Task Roster_CsvIsUtf8BoundedStrictAndUsesTheSamePreviewValidation()
    {
        await using var f = await Fixture.Create(); using var admin = f.Admin();
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent("replace"), "mode"); multipart.Add(new StringContent(Guid.Empty.ToString()), "expectedRosterVersion");
        multipart.Add(new StringContent("email,studentCode,campusCode,status\r\n\"STUDENT100@FPT.EDU.VN\",SE100,HAN,ACTIVE\r\n", Encoding.UTF8), "file", "students.csv");
        var response = await admin.PostAsync("/api/v1/semesters/FALL2026/roster-imports/preview", multipart);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True((await Json(response)).GetProperty("canCommit").GetBoolean());
        using var invalid = new MultipartFormDataContent();
        invalid.Add(new StringContent("replace"), "mode"); invalid.Add(new StringContent(Guid.Empty.ToString()), "expectedRosterVersion");
        invalid.Add(new StringContent("name,email\nFake,student100@fpt.edu.vn"), "file", "bad.csv");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/v1/semesters/FALL2026/roster-imports/preview", invalid)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/semesters/FALL2026/roster-imports/preview", new { schemaVersion = 1, rows = new[] { Row() } })).StatusCode);
        using var oversized = new StringContent(new string('x', 5 * 1024 * 1024 + 1), Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await admin.PostAsync("/api/v1/semesters/FALL2026/roster-imports/preview", oversized)).StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",,,\r\n")]
    public async Task Roster_EmptyCsvCannotReplaceCurrentRoster(string data)
    {
        await using var f = await Fixture.Create(); using var admin = f.Admin();
        await f.Import(admin, "FALL2026", Guid.Empty, [Row()]);
        var roster = await Json(await admin.GetAsync("/api/v1/semesters/FALL2026/student-roster"));
        var version = roster.GetProperty("version").GetGuid();
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent("replace"), "mode");
        multipart.Add(new StringContent(version.ToString()), "expectedRosterVersion");
        multipart.Add(new StringContent("email,studentCode,campusCode,status\r\n" + data), "file", "students.csv");
        var response = await admin.PostAsync("/api/v1/semesters/FALL2026/roster-imports/preview", multipart);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("EMPTY_ROSTER_CSV", await response.Content.ReadAsStringAsync());
        var current = await Json(await admin.GetAsync("/api/v1/semesters/FALL2026/student-roster"));
        Assert.Equal(version, current.GetProperty("version").GetGuid());
        Assert.Single(current.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Roster_CsvFileAtFiveMiBFitsInsideMultipartEnvelope()
    {
        await using var f = await Fixture.Create(); using var admin = f.Admin();
        const string csv = "email,studentCode,campusCode,status\nstudent100@fpt.edu.vn,SE100,HAN,ACTIVE\n";
        var padded = csv.PadRight(5 * 1024 * 1024, '\n');
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent("replace"), "mode");
        multipart.Add(new StringContent(Guid.Empty.ToString()), "expectedRosterVersion");
        multipart.Add(new StringContent(padded), "file", "students.csv");
        var response = await admin.PostAsync("/api/v1/semesters/FALL2026/roster-imports/preview", multipart);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, (await Json(response)).GetProperty("rowCount").GetInt32());
    }

    [Fact]
    public async Task Roster_AdministrationAndInternalAccountsAreNotManagerDirectories()
    {
        await using var f = await Fixture.Create(); using var managerAtAdmin = f.Client(f.AdminApp, 200, AuthRoles.ClubManager);
        Assert.Equal(HttpStatusCode.Forbidden, (await managerAtAdmin.GetAsync("/api/v1/semesters/FALL2026/student-roster")).StatusCode);
        using var admin = f.Admin();
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/v1/semesters/FALL2026/student-roster?campusCode=HCM")).StatusCode);
        using var stranger = f.Client(f.ClubApp, 100, AuthRoles.ClubMember);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync("/api/clubs/1/eligible-members?semesterId=FALL2026&search=Student")).StatusCode);
        using var raw = f.AuthApp.GetTestClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await raw.PostAsJsonAsync("/api/internal/semester-roster/accounts/resolve", new { emails = new[] { "student100@fpt.edu.vn" } })).StatusCode);
        using var manager = f.Manager();
        Assert.Equal(HttpStatusCode.Conflict, (await manager.GetAsync("/api/clubs/1/eligible-members?semesterId=FALL2026&search=Student")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.GetAsync("/api/clubs/1/eligible-members?semesterId=FALL2026&search=a")).StatusCode);
    }

    [Fact]
    public async Task Invitation_RequiresSemesterAndFreshRosterAtInviteConsentAndApprovalWithOneInboxEvent()
    {
        await using var f = await Fixture.Create(); using var admin = f.Admin(); using var manager = f.Manager();
        await f.Import(admin, "FALL2026", Guid.Empty, [Row()]);
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PostAsJsonAsync("/api/clubs/1/members", new { userId = 100, fullName = "Fake", role = AuthRoles.ClubMember })).StatusCode);
        var body = new { userId = 100, fullName = "Forged name", role = AuthRoles.ClubMember, semesterId = "FALL2026" };
        var invited = await Post(manager, "/api/clubs/1/members", body, "invite"); Assert.Equal(HttpStatusCode.Created, invited.StatusCode);
        var value = await Json(invited); var id = value.GetProperty("id").GetInt32();
        Assert.Equal("Student 100", value.GetProperty("fullName").GetString());
        Assert.Equal(id, (await Json(await Post(manager, "/api/clubs/1/members", body, "invite"))).GetProperty("id").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await Post(manager, $"/api/clubs/memberships/{id}/approve", new { note = "Manager cannot consent" }, "early")).StatusCode);
        var roster = await Json(await admin.GetAsync("/api/v1/semesters/FALL2026/student-roster"));
        await f.Import(admin, "FALL2026", roster.GetProperty("version").GetGuid(), [Row(status: "INACTIVE")]);
        using var student = f.Client(f.ClubApp, 100, AuthRoles.ClubMember);
        Assert.Equal((HttpStatusCode)422, (await student.PostAsJsonAsync("/api/clubs/1/join", Join())).StatusCode);
        roster = await Json(await admin.GetAsync("/api/v1/semesters/FALL2026/student-roster"));
        await f.Import(admin, "FALL2026", roster.GetProperty("version").GetGuid(), [Row()]);
        Assert.Equal(HttpStatusCode.OK, (await student.PostAsJsonAsync("/api/clubs/1/join", Join())).StatusCode);
        await f.AuthDb(async db => { (await db.Users.SingleAsync(x => x.Id == 100)).IsLocked = true; await db.SaveChangesAsync(); });
        Assert.Equal((HttpStatusCode)422, (await Post(manager, $"/api/clubs/memberships/{id}/approve", new { note = "Locked student" }, "locked")).StatusCode);
        await f.AuthDb(async db => { (await db.Users.SingleAsync(x => x.Id == 100)).IsLocked = false; await db.SaveChangesAsync(); });
        Assert.Equal(HttpStatusCode.OK, (await Post(manager, $"/api/clubs/memberships/{id}/approve", new { note = "Approved" }, "approve")).StatusCode);
        await f.ClubDb(async db =>
        {
            var row = await db.ClubMemberships.SingleAsync(); Assert.Equal("Approved", row.Status); Assert.True(row.AcceptedClubRules); Assert.NotNull(row.RosterRevisionId);
            Assert.NotNull(row.InvitedRosterRevisionId); Assert.NotEqual(row.InvitedRosterRevisionId, row.RosterRevisionId);
            Assert.NotEqual(row.InvitedRosterVersion, row.RosterVersion);
            Assert.Single(await db.MembershipActions.Where(x => x.Action == "INVITED").ToArrayAsync());
            Assert.Single(await db.OutboxMessages.Where(x => x.Payload.Contains("CLUB_INVITATION")).ToArrayAsync());
        });
        var eligible = await Json(await manager.GetAsync("/api/clubs/1/eligible-members?semesterId=FALL2026&search=Student"));
        Assert.Empty(eligible.GetProperty("items").EnumerateArray());
    }

    private static object Join() => new
    {
        fullName = "Student",
        gender = "Other",
        email = "student100@fpt.edu.vn",
        phoneNumber = "0900000100",
        reason = "Participate in club activities",
        acceptedClubRules = true,
        committedToParticipate = true
    };

    [Fact]
    public async Task Roster_AuthLookupCanReadWhileAnotherScopeHasAnActiveReader()
    {
        await using var f = await Fixture.Create();
        await f.AuthDb(async first =>
        {
            await using var reader = first.Users.OrderBy(u => u.Id).Select(u => u.Id)
                .AsAsyncEnumerable().GetAsyncEnumerator();
            Assert.True(await reader.MoveNextAsync());
            await f.AuthDb(async second => Assert.True(await second.Users.AnyAsync(u => u.Id == reader.Current)));
        });
    }

    [Fact]
    public async Task Roster_SqlServerMigrationAndConcurrentReplacementCommitExactlyOneRevision()
    {
        await using var f = await Fixture.Create(sqlAdmin: true); using var admin = f.Admin();
        var one = await f.Preview(admin, "FALL2026", Guid.Empty, [Row()]);
        var two = await f.Preview(admin, "FALL2026", Guid.Empty, [Row(101)]);
        var replies = await Task.WhenAll(Post(admin, $"/api/v1/semesters/FALL2026/roster-imports/{one.GetProperty("importId").GetGuid()}/commit", new { expectedRosterVersion = Guid.Empty }, "one"),
            Post(admin, $"/api/v1/semesters/FALL2026/roster-imports/{two.GetProperty("importId").GetGuid()}/commit", new { expectedRosterVersion = Guid.Empty }, "two"));
        Assert.Single(replies, x => x.StatusCode == HttpStatusCode.OK); Assert.Single(replies, x => x.StatusCode == HttpStatusCode.Conflict);
        await f.AdminDb(async db =>
        {
            Assert.Equal(3, await db.Semesters.CountAsync()); Assert.Single(await db.Set<SemesterRosterRevision>().ToArrayAsync());
            Assert.Single(await db.Set<SemesterRosterRow>().ToArrayAsync()); Assert.False(db.Database.HasPendingModelChanges());
            Assert.Single(await db.OutboxMessages.Where(x => x.Payload.Contains("SEMESTER_ROSTER_IMPORTED")).ToArrayAsync());
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Roster_ImportRevisionAndRowsCannotBeRewrittenOrDeleted(int mode)
    {
        await using var f = await Fixture.Create(); using var admin = f.Admin(); await f.Import(admin, "FALL2026", Guid.Empty, [Row()]);
        await f.AdminDb(async db =>
        {
            async Task Save()
            {
                if (mode == 0) db.SaveChanges();
                else if (mode == 1) db.SaveChanges(false);
                else if (mode == 2) await db.SaveChangesAsync(); else await db.SaveChangesAsync(false);
            }
            (await db.Set<SemesterRosterImport>().SingleAsync()).CandidatesJson = "[]";
            await Assert.ThrowsAsync<InvalidOperationException>(Save); db.ChangeTracker.Clear();
            db.Remove(await db.Set<SemesterRosterRevision>().SingleAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(Save); db.ChangeTracker.Clear();
            (await db.Set<SemesterRosterRow>().SingleAsync()).Active = false;
            await Assert.ThrowsAsync<InvalidOperationException>(Save);
        });
    }

    [Fact]
    public async Task Read_ReturnsFullCampusSummaryCountsAlongsideFilteredResults()
    {
        await using var f = await Fixture.Create(); using var admin = f.Admin();
        var empty = await Json(await admin.GetAsync("/api/v1/semesters/FALL2026/student-roster"));
        Assert.Equal("ROSTER_UNAVAILABLE", empty.GetProperty("availability").GetString());
        Assert.Equal(0, empty.GetProperty("totalRosterCount").GetInt32());
        Assert.Equal(0, empty.GetProperty("activeCount").GetInt32());
        Assert.Equal(0, empty.GetProperty("inactiveCount").GetInt32());

        await f.Import(admin, "FALL2026", Guid.Empty, [Row(100, "ACTIVE"), Row(101, "INACTIVE")]);

        var unfiltered = await Json(await admin.GetAsync("/api/v1/semesters/FALL2026/student-roster"));
        Assert.Equal(2, unfiltered.GetProperty("totalRosterCount").GetInt32());
        Assert.Equal(1, unfiltered.GetProperty("activeCount").GetInt32());
        Assert.Equal(1, unfiltered.GetProperty("inactiveCount").GetInt32());
        Assert.Equal(2, unfiltered.GetProperty("totalItems").GetInt32());

        var filtered = await Json(await admin.GetAsync("/api/v1/semesters/FALL2026/student-roster?status=ACTIVE&search=SE100"));
        Assert.Equal(1, filtered.GetProperty("totalItems").GetInt32());
        Assert.Equal(2, filtered.GetProperty("totalRosterCount").GetInt32());
        Assert.Equal(1, filtered.GetProperty("activeCount").GetInt32());
        Assert.Equal(1, filtered.GetProperty("inactiveCount").GetInt32());
    }

    [Fact]
    public async Task Roster_AllowsAnyValidEmailDomainByDefaultAndRejectsMalformedEmails()
    {
        await using var f = await Fixture.Create(schoolEmailDomains: null);
        using var staff = f.Admin();
        using var auth = f.AuthApp.GetTestClient();

        var invalidPreview = await f.Preview(staff, "FALL2026", Guid.Empty, [
            new { email = "not-an-email", studentCode = "SE999001", campusCode = "HAN", status = "ACTIVE" },
            new { email = "student@localhost", studentCode = "SE999002", campusCode = "HAN", status = "ACTIVE" },
        ]);
        Assert.False(invalidPreview.GetProperty("canCommit").GetBoolean());
        var errors = invalidPreview.GetProperty("errors");
        Assert.Equal(2, errors.GetArrayLength());
        Assert.Equal("SCHOOL_EMAIL_REQUIRED", errors[0].GetProperty("code").GetString());
        Assert.Equal("SCHOOL_EMAIL_REQUIRED", errors[1].GetProperty("code").GetString());

        var validPreview = await f.Preview(staff, "FALL2026", Guid.Empty, [
            new { email = "student.personal@gmail.com", studentCode = "SE999001", campusCode = "HAN", status = "ACTIVE" },
            new { email = "sv.custom@outlook.com", studentCode = "SE999002", campusCode = "HAN", status = "ACTIVE" },
        ]);
        Assert.True(validPreview.GetProperty("canCommit").GetBoolean());
        Assert.Equal(0, validPreview.GetProperty("errors").GetArrayLength());
        Assert.Equal(2, validPreview.GetProperty("newAccounts").GetInt32());

        var importId = validPreview.GetProperty("importId").GetGuid();
        var commit = await Post(staff, $"/api/v1/semesters/FALL2026/roster-imports/{importId}/commit",
            new { expectedRosterVersion = Guid.Empty }, "any-domain-commit");
        Assert.Equal(HttpStatusCode.OK, commit.StatusCode);

        auth.DefaultRequestHeaders.Add("Origin", "https://fptux-clubhub-ui.pages.dev");
        var login = await auth.PostAsJsonAsync("/api/auth/google", new { credential = "student.personal@gmail.com" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact]
    public async Task Roster_RequiresOperatorPasswordForPubliclyRegisteredPersonalEmail()
    {
        await using var f = await Fixture.Create(schoolEmailDomains: null);
        using var staff = f.Admin();
        using var auth = f.AuthApp.GetTestClient();
        using var systemAdmin = f.Client(f.AuthApp, 901, AuthRoles.Admin);
        const string personalEmail = "public.student@outlook.com";
        const string publicPassword = "public-test-password";
        const string operatorPassword = "operator-test-password";

        var school = await auth.PostAsJsonAsync("/api/auth/internal/register",
            new { username = "managed-student", email = "managed@fpt.edu.vn", password = publicPassword, displayName = "Managed Student" });
        Assert.Equal(HttpStatusCode.Forbidden, school.StatusCode);
        Assert.Equal("SCHOOL_ACCOUNT_MANAGED", (await Json(school)).GetProperty("code").GetString());
        var registration = await auth.PostAsJsonAsync("/api/auth/internal/register",
            new { username = "personal-student", email = personalEmail, password = publicPassword, displayName = "Personal Student" });
        Assert.Equal(HttpStatusCode.Created, registration.StatusCode);
        var userId = (await Json(registration)).GetProperty("userId").GetInt32();

        await f.Import(staff, "FALL2026", Guid.Empty,
            [new { email = personalEmail, studentCode = "SE999010", campusCode = "HAN", status = "ACTIVE" }]);
        auth.DefaultRequestHeaders.Add("Origin", "https://fptux-clubhub-ui.pages.dev");
        Task<HttpResponseMessage> Login(string password) => auth.PostAsJsonAsync("/api/auth/email-login", new { email = personalEmail, password });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(publicPassword)).StatusCode);

        // An older personal credential has no reliable record of who set it.
        await f.AuthDb(async db =>
        {
            var account = await db.Users.SingleAsync(x => x.Id == userId);
            account.PasswordSetByOperator = null;
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(publicPassword)).StatusCode);
        var changed = await systemAdmin.PutAsJsonAsync($"/api/users/{userId}/password", new { password = operatorPassword });
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login(operatorPassword)).StatusCode);
    }

    private static Task<JsonElement> Json(HttpResponseMessage value) => value.Content.ReadFromJsonAsync<JsonElement>();
    private static Task<HttpResponseMessage> Post(HttpClient client, string url, object body, string key)
    { var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) }; request.Headers.Add("Idempotency-Key", key); return client.SendAsync(request); }
    private sealed class Clock : TimeProvider { internal DateTimeOffset Utc { get; set; } = Instant; public override DateTimeOffset GetUtcNow() => Utc; }
    private sealed class Fixture(SqliteConnection authConnection, SqliteConnection? adminConnection, SqliteConnection clubConnection,
        WebApplication auth, WebApplication admin, WebApplication club, Clock clock, string? sqlConnection) : IAsyncDisposable
    {
        internal WebApplication AuthApp => auth; internal WebApplication AdminApp => admin; internal WebApplication ClubApp => club;
        internal Clock Clock => clock;
        internal static async Task<Fixture> Create(bool sqlAdmin = false, string? schoolEmailDomains = "fpt.edu.vn")
        {
            // Keep the seeded auth database alive without sharing a connection between requests.
            var authConnectionString = $"Data Source=RosterAuth_{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
            var authKeeper = new SqliteConnection(authConnectionString);
            var b = sqlAdmin ? null : new SqliteConnection("Data Source=:memory:"); var c = new SqliteConnection("Data Source=:memory:");
            await authKeeper.OpenAsync(); if (b is not null) await b.OpenAsync(); await c.OpenAsync(); var clock = new Clock();
            var sqlConnection = sqlAdmin ? new SqlConnectionStringBuilder(
                Environment.GetEnvironmentVariable("ADMIN_SERVICE_TEST_CONNECTION_STRING")
                ?? "Server=(localdb)\\ClubManagerApiTests;Integrated Security=True;TrustServerCertificate=True")
            {
                InitialCatalog = "ClubHub_RosterTests_" + Guid.NewGuid().ToString("N"),
            }.ConnectionString : null;
            WebApplication admin = null!;
            var ab = Builder(clock, authService: true, schoolEmailDomains);
            var dbOptions = ab.Services.Single(x => x.ServiceType == typeof(DbContextOptions<AuthDbContext>));
            ab.Services.Remove(dbOptions);
            ab.Services.AddDbContext<AuthDbContext>(x => x.UseSqlite(authConnectionString));
            ab.Services.AddClubAccessClient(ab.Configuration);
            ab.Services.AddSingleton<IGoogleIdTokenValidator, RosterTestGoogleValidator>();
            ab.Services.AddSingleton(_ => new SemesterRosterClient(
                new HttpClient(new AcademicForwarder(() => admin.GetTestClient())) { BaseAddress = new Uri("http://roster/") }, ab.Configuration));
            ab.Services.AddSingleton(new CanonicalAcademicClient(new HttpClient(new AcademicForwarder(() => admin.GetTestClient())) { BaseAddress = new Uri("http://academic/") }, ab.Configuration));
            var auth = ab.Build(); auth.UseRateLimiter(); Pipeline(auth);
            AuthService.Endpoints.AuthEndpoints.MapAuthEndpoints(auth);
            AuthService.Endpoints.InternalAccountEndpoints.MapInternalAccountEndpoints(auth);
            AuthRosterEndpoints.MapSchoolAccountEndpoints(auth); AuthProfiles.MapCanonicalProfileEndpoints(auth);
            await Db<AuthDbContext>(auth, async db =>
            {
                await db.Database.EnsureCreatedAsync();
                var student = new AuthService.Models.Role { Name = AuthRoles.ClubMember }; var manager = new AuthService.Models.Role { Name = AuthRoles.ClubManager };
                var sa = new AuthService.Models.Role { Name = AuthRoles.StudentAffairsAdmin }; var global = new AuthService.Models.Role { Name = AuthRoles.Admin };
                foreach (var id in new[] { 100, 101, 102, 103, 104, 105, 200, 900, 901 })
                {
                    var user = new AuthService.Models.User
                    {
                        Id = id,
                        Username = "student" + id,
                        Email = $"student{id}@fpt.edu.vn",
                        FullName = "Student " + id,
                        CampusCode = id == 105 ? CampusCodes.HoChiMinh : CampusCodes.Hanoi,
                        IsLocked = id == 102,
                        IsActive = id != 103
                    };
                    user.UserRoles.Add(new AuthService.Models.UserRole { Role = id == 200 ? manager : id is 104 or 900 ? sa : id == 901 ? global : student }); db.Add(user);
                }
                await db.SaveChangesAsync();
            }); await auth.StartAsync();
            var bb = Builder(clock, schoolEmailDomains: schoolEmailDomains); bb.Services.AddDbContext<AdminDbContext>(x => { if (sqlConnection is null) x.UseSqlite(b!); else x.UseSqlServer(sqlConnection); });
            bb.Services.AddAuthorization(options => options.AddPolicy(AdminPolicies.BackofficeUser, p => p.RequireRole(AuthRoles.Admin, AuthRoles.StudentAffairsAdmin)));
            bb.Services.AddAuthorization(options => options.AddPolicy(AdminPolicies.AnyActor, p => p.RequireAuthenticatedUser()));
            bb.Services.AddSingleton(new SchoolAccountClient(auth.GetTestClient(), bb.Configuration));
            admin = bb.Build(); Pipeline(admin); AdminRosterEndpoints.MapSemesterRosterEndpoints(admin); AdminService.Endpoints.AcademicProfileEndpoints.MapAcademicProfileEndpoints(admin);
            await Db<AdminDbContext>(admin, async db =>
            {
                if (sqlAdmin) await db.GetService<IMigrator>().MigrateAsync("20261013145324_StudentCompletionDefaults");
                else await db.Database.EnsureCreatedAsync();
                db.Semesters.AddRange(new Semester { SemesterCode = "SUMMER2026", StartDate = Instant.AddMonths(-4), EndDate = Instant.AddMonths(-2), IsActive = false },
                    new Semester { SemesterCode = "FALL2026", StartDate = Instant.AddMonths(-1), EndDate = Instant.AddMonths(2), IsActive = true },
                    new Semester { SemesterCode = "SPRING2027", StartDate = Instant.AddMonths(3), EndDate = Instant.AddMonths(5), IsActive = false });
                await db.SaveChangesAsync();
                if (sqlAdmin) await db.Database.MigrateAsync();
            }); await admin.StartAsync();
            var cb = Builder(clock, schoolEmailDomains: schoolEmailDomains); cb.Services.AddDbContext<ClubDbContext>(x => x.UseSqlite(c));
            cb.Services.AddSingleton(new SemesterRosterClient(admin.GetTestClient(), cb.Configuration));
            cb.Services.AddSingleton(new CurrentUserProfileClient(auth.GetTestClient(), cb.Configuration));
            var club = cb.Build(); Pipeline(club); ClubEligible.MapClubRosterEligibilityEndpoints(club); ClubMembers.MapMemberManagementEndpoints(club); ClubJoins.MapMembershipEndpoints(club);
            await Db<ClubDbContext>(club, async db =>
            {
                await db.Database.EnsureCreatedAsync(); var row = new Club
                {
                    Id = 1,
                    Code = "ROSTER",
                    Name = "Roster Club",
                    Category = ClubCategories.Other,
                    CampusCode = CampusCodes.Hanoi,
                    IsActive = true,
                    IsRecruiting = true
                };
                row.ManagerAssignments.Add(new ClubManagerAssignment { ManagerUserId = 200, ManagerName = "Manager", IsActive = true }); db.Add(row); await db.SaveChangesAsync();
            }); await club.StartAsync(); return new(authKeeper, b, c, auth, admin, club, clock, sqlConnection);
        }
        private static WebApplicationBuilder Builder(Clock clock, bool authService = false, string? schoolEmailDomains = "fpt.edu.vn")
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" }); builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Issuer"] = "ClubReportHub",
                ["Jwt:Audience"] = "ClubReportHub.Client",
                ["Jwt:SigningKey"] = Key,
                ["Security:InternalWorkflowToken"] = Secret,
                ["Roster:SchoolEmailDomains"] = schoolEmailDomains,
                ["GoogleAuthentication:ClientId"] = "test-client"
            });
            if (authService) builder.Services.AddAuthServices(builder.Configuration, builder.Environment);
            else builder.Services.AddClubReportJwtValidation(builder.Configuration, builder.Environment);
            builder.Services.AddSingleton<TimeProvider>(clock); return builder;
        }
        private static void Pipeline(WebApplication app) { app.UseAuthentication(); app.UseAuthorization(); }
        internal HttpClient Admin() => Client(admin, 900, AuthRoles.StudentAffairsAdmin);
        internal HttpClient Manager() => Client(club, 200, AuthRoles.ClubManager);
        internal HttpClient Client(WebApplication app, int id, string role)
        {
            var token = new JwtSecurityToken("ClubReportHub", "ClubReportHub.Client", [new Claim(JwtRegisteredClaimNames.Sub, id.ToString()), new Claim(ClaimTypes.Role, role), new Claim("campus", CampusCodes.Hanoi)],
                DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddHours(1), new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256));
            var client = app.GetTestClient(); client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token)); return client;
        }
        internal async Task<JsonElement> Preview(HttpClient actor, string semester, Guid version, object[] rows)
        {
            var response = await actor.PostAsJsonAsync($"/api/v1/semesters/{semester}/roster-imports/preview", new { schemaVersion = 1, rows, expectedRosterVersion = version });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); return await Json(response);
        }
        internal async Task<JsonElement> Import(HttpClient actor, string semester, Guid version, object[] rows)
        {
            var preview = await Preview(actor, semester, version, rows); Assert.True(preview.GetProperty("canCommit").GetBoolean());
            var result = await Post(actor, $"/api/v1/semesters/{semester}/roster-imports/{preview.GetProperty("importId").GetGuid()}/commit", new { expectedRosterVersion = version }, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.OK, result.StatusCode); return await Json(result);
        }
        internal Task AuthDb(Func<AuthDbContext, Task> action) => Db(auth, action);
        internal Task AdminDb(Func<AdminDbContext, Task> action) => Db(admin, action);
        internal Task ClubDb(Func<ClubDbContext, Task> action) => Db(club, action);
        private static async Task Db<T>(WebApplication app, Func<T, Task> action) where T : DbContext
        { await using var scope = app.Services.CreateAsyncScope(); await action(scope.ServiceProvider.GetRequiredService<T>()); }
        public async ValueTask DisposeAsync()
        {
            if (sqlConnection is not null)
            {
                if (!new SqlConnectionStringBuilder(sqlConnection).InitialCatalog.StartsWith("ClubHub_RosterTests_", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected test database.");
                await AdminDb(async db => await db.Database.EnsureDeletedAsync());
            }
            await club.DisposeAsync(); await admin.DisposeAsync(); await auth.DisposeAsync(); await clubConnection.DisposeAsync();
            if (adminConnection is not null) await adminConnection.DisposeAsync(); await authConnection.DisposeAsync();
        }
    }

    private sealed class RosterTestGoogleValidator : IGoogleIdTokenValidator
    {
        public Task<GoogleIdentity?> ValidateAsync(string credential, CancellationToken cancellationToken = default) =>
            Task.FromResult<GoogleIdentity?>(new("google-" + credential, credential, true, "fpt.edu.vn"));
    }

    private sealed class AcademicForwarder(Func<HttpClient> client) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var forwarded = new HttpRequestMessage(request.Method, request.RequestUri) { Content = request.Content };
            foreach (var header in request.Headers) forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
            using var destination = client(); return await destination.SendAsync(forwarded, ct);
        }
    }
}
