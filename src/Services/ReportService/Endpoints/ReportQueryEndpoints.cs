using System.Security.Claims;
using ClubReportHub.Shared.Auth;
using Microsoft.EntityFrameworkCore;
using ReportService.Clients;
using ReportService.Contracts;
using ReportService.Data;
using ReportService.Extensions;
using ReportService.Models;
using ReportService.Services;

namespace ReportService.Endpoints;

public static class ReportQueryEndpoints
{
    public static void MapReportQueryEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/", ListReports);
        group.MapGet("/summary", GetReportSummary);
        group.MapGet("/aggregate", GetReportAggregate)
            .RequireAuthorization(AuthPolicies.StudentAffairsAdministration);
        group.MapGet("/{id:int}", GetReport);
    }

    private static async Task<IResult> ListReports(
        int? clubId,
        string? status,
        string? period,
        string? tag,
        int page,
        int pageSize,
        ReportDbContext db,
        ClaimsPrincipal user,
        HttpContext httpContext,
        ClubAccessClient clubAccess,
        ClubDirectoryClient clubDirectory,
        CancellationToken cancellationToken)
    {
        page = Math.Max(page, 1);
        pageSize = pageSize is <= 0 or > 100 ? 20 : pageSize;

        var baseQuery = db.Reports.AsNoTracking();
        if (ClubDirectoryClient.RequiresCampusScope(user))
        {
            var clubIds = await clubDirectory.GetCampusClubIdsAsync(httpContext);
            if (clubIds is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            baseQuery = baseQuery.Where(report => clubIds.Contains(report.ClubId));
        }
        if (string.IsNullOrWhiteSpace(status))
        {
            baseQuery = baseQuery.Where(x => x.Status != ReportStatuses.Archived);
        }

        var reviewer = ReportExtensions.IsReportReviewer(user);
        var financeVisibleClubIds = new HashSet<int>();
        if (!reviewer)
        {
            var access = await clubAccess.GetMyAccessAsync(httpContext.GetBearerToken(), cancellationToken);
            baseQuery = FilterVisibleReports(baseQuery, access, user.GetUserId(), out financeVisibleClubIds);
        }

        if (clubId.HasValue)
        {
            baseQuery = baseQuery.Where(x => x.ClubId == clubId);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            baseQuery = baseQuery.Where(x => x.Status == status);
        }

        if (!string.IsNullOrWhiteSpace(period))
        {
            var periods = ReportPeriodAliases(period);
            baseQuery = baseQuery.Where(x => periods.Contains(x.Period));
        }

        if (!string.IsNullOrWhiteSpace(tag))
        {
            baseQuery = baseQuery.Where(x => x.Tag == tag);
        }

        var total = await baseQuery.CountAsync(cancellationToken);
        var rows = await baseQuery
            .OrderByDescending(x => x.UpdatedAtUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Include(x => x.UploadedFile)
            .Include(x => x.Details)
            .Include(x => x.Attachments)
            .Include(x => x.Feedback)
            .AsSplitQuery()
            .ToListAsync(cancellationToken);

        var authorId = user.GetUserId();
        return Results.Ok(new
        {
            total,
            page,
            pageSize,
            items = rows.Select(report => ReportMappers.ToResponse(
                report,
                reviewer || report.CreatedByUserId == authorId || financeVisibleClubIds.Contains(report.ClubId)))
        });
    }

    private static IQueryable<Report> FilterVisibleReports(
        IQueryable<Report> query,
        IEnumerable<ClubAccessSnapshot> access,
        int? userId,
        out HashSet<int> financeVisibleClubIds)
    {
        var managedClubIds = new HashSet<int>();
        var financeClubIds = new HashSet<int>();
        var visibleClubIds = new HashSet<int>();
        foreach (var club in access)
        {
            if (club.CanManage) managedClubIds.Add(club.ClubId);
            if (club.CanManage || club.CanManageFinance || club.HasCapability("club.finance.read")) financeClubIds.Add(club.ClubId);
            if (club.CanView) visibleClubIds.Add(club.ClubId);
        }
        financeVisibleClubIds = financeClubIds;
        var financialTypes = ReportExtensions.FinancialReportTypes;
        return query.Where(report =>
            managedClubIds.Contains(report.ClubId)
            || report.CreatedByUserId == userId
            || (financeClubIds.Contains(report.ClubId)
                && (financialTypes.Contains(report.ReportType.Trim().ToUpper().Replace(" ", "_"))
                    || financialTypes.Contains(report.Tag.Trim().ToUpper().Replace(" ", "_"))
                    || (report.ReportType == "FUTURE_EVENT" && report.Status != ReportStatuses.Draft)))
            || (visibleClubIds.Contains(report.ClubId) && report.Status == ReportStatuses.Approved
                && !financialTypes.Contains(report.ReportType.Trim().ToUpper().Replace(" ", "_"))
                && !financialTypes.Contains(report.Tag.Trim().ToUpper().Replace(" ", "_"))));
    }

    private static string[] ReportPeriodAliases(string period)
    {
        var value = period.Trim().ToUpperInvariant();
        foreach (var (longName, shortName) in new[] { ("SPRING", "SP"), ("SUMMER", "SU"), ("FALL", "FA") })
        {
            var prefix = value.StartsWith(longName, StringComparison.Ordinal) ? longName : shortName;
            if (!value.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var year = value[prefix.Length..];
            if ((year.Length is 2 or 4) && year.All(char.IsAsciiDigit))
            {
                if (year.Length == 2) year = $"20{year}";
                return year.StartsWith("20", StringComparison.Ordinal)
                    ? [$"{longName}{year}", $"{shortName}{year}", $"{shortName}{year[2..]}"]
                    : [$"{longName}{year}", $"{shortName}{year}"];
            }
        }
        return [period.Trim()];
    }

    private static async Task<IResult> GetReportSummary(
        ReportDbContext db,
        ClaimsPrincipal user,
        HttpContext httpContext,
        ClubAccessClient clubAccess,
        ClubDirectoryClient clubDirectory,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var query = db.Reports.AsNoTracking().Where(x => x.Status != ReportStatuses.Archived);
        if (ClubDirectoryClient.RequiresCampusScope(user))
        {
            var clubIds = await clubDirectory.GetCampusClubIdsAsync(httpContext);
            if (clubIds is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            query = query.Where(report => clubIds.Contains(report.ClubId));
        }
        if (!ReportExtensions.IsReportReviewer(user))
        {
            var access = await clubAccess.GetMyAccessAsync(httpContext.GetBearerToken(), cancellationToken);
            query = FilterVisibleReports(query, access, user.GetUserId(), out _);
        }

        var summary = await query
            .GroupBy(_ => 1)
            .Select(g => new ReportSummaryResponse(
                g.Count(),
                g.Sum(x => x.Status == ReportStatuses.Draft ? 1 : 0),
                g.Sum(x => (x.Status == ReportStatuses.Submitted || x.Status == ReportStatuses.AwaitingFinance) ? 1 : 0),
                g.Sum(x => x.Status == ReportStatuses.UnderReview ? 1 : 0),
                g.Sum(x => x.Status == ReportStatuses.Approved ? 1 : 0),
                g.Sum(x => x.Status == ReportStatuses.Rejected ? 1 : 0),
                g.Sum(x => ((x.Status == ReportStatuses.Draft || x.Status == ReportStatuses.Rejected) && x.DueDate < today) ? 1 : 0)))
            .FirstOrDefaultAsync(cancellationToken);

        return Results.Ok(summary ?? new ReportSummaryResponse(0, 0, 0, 0, 0, 0, 0));
    }

    private static async Task<IResult> GetReportAggregate(
        string? period,
        ReportDbContext db,
        HttpContext httpContext,
        ClubDirectoryClient clubDirectory,
        CancellationToken cancellationToken)
    {
        var query = db.Reports.AsNoTracking().Where(x => x.Status == ReportStatuses.Approved);
        if (ClubDirectoryClient.RequiresCampusScope(httpContext.User))
        {
            var clubIds = await clubDirectory.GetCampusClubIdsAsync(httpContext);
            if (clubIds is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            query = query.Where(report => clubIds.Contains(report.ClubId));
        }
        if (!string.IsNullOrWhiteSpace(period))
        {
            var periods = ReportPeriodAliases(period);
            query = query.Where(x => periods.Contains(x.Period));
        }

        var reportStats = await query
            .Select(r => new
            {
                r.ClubId,
                r.ClubName,
                ActivityCount = r.Details.Count,
                ParticipantCount = r.Details.Sum(d => d.ParticipantCount)
            })
            .ToListAsync(cancellationToken);

        var clubs = reportStats
            .GroupBy(x => new { x.ClubId, x.ClubName })
            .Select(group => new ClubAggregationRow(
                group.Key.ClubId,
                group.Key.ClubName,
                group.Count(),
                group.Sum(x => x.ActivityCount),
                group.Sum(x => x.ParticipantCount)))
            .OrderByDescending(x => x.Participants)
            .ToArray();

        return Results.Ok(new AggregationResponse(
            period,
            reportStats.Count,
            reportStats.Sum(x => x.ActivityCount),
            reportStats.Sum(x => x.ParticipantCount),
            clubs));
    }

    private static async Task<IResult> GetReport(
        int id,
        ReportDbContext db,
        ClaimsPrincipal user,
        HttpContext httpContext,
        ClubAccessClient clubAccess,
        CancellationToken cancellationToken)
    {
        var report = await db.Reports
            .AsNoTracking()
            .Include(x => x.UploadedFile)
            .Include(x => x.Details)
            .Include(x => x.Attachments)
            .Include(x => x.Feedback)
            .AsSplitQuery()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (report is null)
        {
            return Results.NotFound();
        }

        if (!await ReportExtensions.CanReadReportAsync(report, user, clubAccess, httpContext, cancellationToken))
        {
            return Results.Forbid();
        }

        var includeFinance = await ReportExtensions.CanViewFinanceAsync(report, user, clubAccess, httpContext, cancellationToken);
        return Results.Ok(ReportMappers.ToResponse(report, includeFinance));
    }
}
