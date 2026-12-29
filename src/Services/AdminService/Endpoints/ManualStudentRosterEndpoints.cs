using AdminService.Data;
using AdminService.Services;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using ClubReportHub.Shared.Rosters;
using Microsoft.EntityFrameworkCore;
using static ClubReportHub.Shared.Rosters.RosterErrors;

namespace AdminService.Endpoints;

public static partial class SemesterRosterEndpoints
{
    private static async Task<IResult> AddStudent(string identifier, string? campusCode, HttpContext http,
        AdminDbContext db, SchoolAccountClient accounts, CancellationToken ct)
    {
        var campus = Campus(campusCode, http);
        var semester = await SemesterRosterWorkflow.Semester(identifier, db, ct);
        var input = await BoundedJsonRequest.ReadAsync<ManualStudentInput>(http, 4096, ct);
        var email = input.Email?.Trim().ToLowerInvariant() ?? "";
        var name = input.FullName?.Trim() ?? "";
        var code = input.StudentCode?.Trim().ToUpperInvariant() ?? "";
        Check(name is { Length: > 0 and <= 200 } && code is { Length: > 0 and <= 40 }
            && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            && email.Length <= 200 && accounts.IsSchoolEmail(email) && StudentInitialPassword.IsValid(input.InitialPassword),
            400, "INVALID_STUDENT", "Kiểm tra họ tên, email trường, mã sinh viên và mật khẩu được tạo.");
        Check(Guid.TryParseExact(http.Request.Headers["Idempotency-Key"].ToString(), "D", out var enrollmentId)
            && enrollmentId != Guid.Empty, 400, "INVALID_ENROLLMENT_KEY", "Không xác định được lần thêm sinh viên.");
        await SemesterRosterWorkflow.Current(semester, campus, db, ct);
        http.Response.Headers.CacheControl = "no-store";
        return await ApiOperations.ExecuteAsync(http, db, new { campus, semester.Id, input }, async () =>
        {
            var header = await db.Set<SemesterRoster>()
                .SingleOrDefaultAsync(x => x.SemesterId == semester.Id && x.CampusCode == campus, ct);
            Check(input.ExpectedRosterVersion == (header?.Version ?? Guid.Empty), 409, "ROSTER_CHANGED",
                "Danh sách đã thay đổi. Tải lại danh sách trước khi thêm sinh viên.");
            var previous = header is null ? [] : await db.Set<SemesterRosterRow>().AsNoTracking()
                .Where(x => x.RevisionId == header.RevisionId).ToArrayAsync(ct);
            Check(!previous.Any(row => row.Email.Equals(email, StringComparison.OrdinalIgnoreCase)
                || row.StudentCode.Equals(code, StringComparison.OrdinalIgnoreCase)), 409, "DUPLICATE_STUDENT",
                "Email hoặc mã sinh viên đã có trong danh sách học kỳ.");

            var prepared = await accounts.PrepareManualAsync(new(campus, email, input.InitialPassword, enrollmentId, name), ct);
            var student = prepared.Account;
            Check(student is { UserId: > 0, IsActive: true, IsLocked: false, IsStudent: true, IsSchoolEmail: true }
                && student.CampusCode == campus && student.Email == email, 409, "STUDENT_ACCOUNT_CONFLICT",
                "Tài khoản không khớp sinh viên hoặc campus.");
            Check(!previous.Any(row => row.UserId == student.UserId), 409, "DUPLICATE_STUDENT",
                "Tài khoản sinh viên đã có trong danh sách học kỳ.");
            if (header is null)
            {
                header = new SemesterRoster { SemesterId = semester.Id, CampusCode = campus };
                db.Add(header);
            }
            var revision = new SemesterRosterRevision
            {
                RosterId = header.Id, Source = "MANUAL", SourceRevisionId = header.RevisionId == Guid.Empty ? null : header.RevisionId,
                ActorId = http.User.GetUserId(), ImportedAt = Now(http)
            };
            db.Add(revision);
            header.RevisionId = revision.Id;
            header.Version = revision.Version;
            db.AddRange(previous.Select(row => new SemesterRosterRow
            {
                RevisionId = revision.Id, UserId = row.UserId, StudentCode = row.StudentCode,
                Email = row.Email, CampusCode = row.CampusCode, Active = row.Active
            }));
            db.Add(new SemesterRosterRow
            {
                RevisionId = revision.Id, UserId = student.UserId, StudentCode = code,
                Email = student.Email, CampusCode = campus, Active = true
            });
            return Results.Ok(new { student.UserId, student.Email, student.FullName, studentCode = code,
                revision.Version, prepared.InitialPasswordSet });
        }, ct);
    }

    private static async Task<IResult> SetInitialStudentPassword(string identifier, int userId, string? campusCode,
        HttpContext http, AdminDbContext db, SchoolAccountClient accounts, CancellationToken ct)
    {
        var campus = Campus(campusCode, http);
        var semester = await SemesterRosterWorkflow.Semester(identifier, db, ct);
        var input = await BoundedJsonRequest.ReadAsync<InitialStudentPasswordInput>(http, 4096, ct);
        Check(StudentInitialPassword.IsValid(input.InitialPassword), 400, "INVALID_INITIAL_PASSWORD",
            "Hãy tạo mật khẩu ban đầu mới.");
        Check(semester.IsActive, 409, "SEMESTER_INACTIVE", "Chỉ cấp mật khẩu từ danh sách của học kỳ đang hoạt động.");
        await SemesterRosterWorkflow.Current(semester, campus, db, ct);
        http.Response.Headers.CacheControl = "no-store";
        return await ApiOperations.ExecuteAsync(http, db, new { campus, semester.Id, input }, async () =>
        {
            var row = await (from header in db.Set<SemesterRoster>()
                             join student in db.Set<SemesterRosterRow>() on header.RevisionId equals student.RevisionId
                             where header.SemesterId == semester.Id && header.CampusCode == campus
                                 && student.UserId == userId && student.CampusCode == campus && student.Active
                             select student).SingleOrDefaultAsync(ct);
            Check(row is not null, 404, "STUDENT_NOT_FOUND", "Sinh viên không có trong danh sách đang học của campus.");
            var prepared = await accounts.PrepareManualAsync(new(campus, row!.Email, input.InitialPassword, UserId: userId), ct);
            Check(prepared.InitialPasswordSet && prepared.Account.UserId == userId, 409, "STUDENT_ACCOUNT_CONFLICT",
                "Không xác nhận được việc cấp mật khẩu.");
            return Results.Ok(new { prepared.Account.UserId, prepared.Account.Email, prepared.InitialPasswordSet });
        }, ct);
    }
}
