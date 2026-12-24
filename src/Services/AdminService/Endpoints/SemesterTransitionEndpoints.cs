using AdminService.Security;
using AdminService.Services;
using ClubReportHub.Shared.Auth;

namespace AdminService.Endpoints;

internal static class SemesterTransitionEndpoints
{
    internal static void MapSemesterTransitionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/semesters/transition").RequireAuthorization(AdminPolicies.BackofficeUser);
        group.MapGet("/", async (SemesterTransition transition, HttpContext http, CancellationToken ct) =>
        {
            if (!CanRead(http, transition)) return Results.Forbid();
            var result = await transition.Read(ct);
            return result is null ? Results.NoContent() : Results.Ok(result);
        });
        group.MapPost("/{id:guid}/review", async (Guid id, SemesterTransition transition, HttpContext http, CancellationToken ct) =>
        {
            if (!CanRead(http, transition)) return Results.Forbid();
            return await transition.Review(id, http.User.GetUserId(), ct) ? Results.NoContent() :
                Results.Conflict(new { code = "SEMESTER_PREPARATION_INCOMPLETE", message = "Cần cập nhật đủ dữ liệu trong giai đoạn chuẩn bị." });
        });
    }

    private static bool CanRead(HttpContext http, SemesterTransition transition) =>
        http.User.IsInRole(AuthRoles.Admin) || http.User.GetCampus() == transition.Campus;
}
