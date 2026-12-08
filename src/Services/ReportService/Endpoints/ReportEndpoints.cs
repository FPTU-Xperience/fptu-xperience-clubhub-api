using ClubReportHub.Shared.Auth;
using Microsoft.EntityFrameworkCore;
using ReportService.Clients;
using ReportService.Data;

namespace ReportService.Endpoints;

public static class ReportEndpoints
{
    public static void MapReportEndpoints(this WebApplication app)
    {
        var reports = app.MapGroup("/api/reports")
            .WithTags("Reports")
            .RequireAuthorization(AuthPolicies.BusinessAccess)
            .AddEndpointFilter(RequireReportCampusAsync);

        reports.MapReportQueryEndpoints();
        reports.MapReportCrudEndpoints();
        reports.MapReportFileEndpoints();
        reports.MapReportWorkflowEndpoints();
    }

    private static async ValueTask<object?> RequireReportCampusAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var routeId = http.Request.RouteValues["reportId"] ?? http.Request.RouteValues["id"];
        if (!ClubDirectoryClient.RequiresCampusScope(http.User) || !int.TryParse(routeId?.ToString(), out var id))
        {
            return await next(context);
        }

        var db = http.RequestServices.GetRequiredService<ReportDbContext>();
        var clubId = await db.Reports.Where(report => report.Id == id).Select(report => (int?)report.ClubId)
            .FirstOrDefaultAsync(http.RequestAborted);
        if (!clubId.HasValue)
        {
            return Results.NotFound();
        }

        var directory = http.RequestServices.GetRequiredService<ClubDirectoryClient>();
        var clubIds = await directory.GetCampusClubIdsAsync(http);
        if (clubIds is null)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        if (!clubIds.Contains(clubId.Value))
        {
            return Results.NotFound();
        }

        return await next(context);
    }
}
