using System.Security.Claims;
using ActivityService.Data;
using ActivityService.Models;
using ClubReportHub.Shared.Auth;
using ClubReportHub.Shared.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ActivityService.Endpoints;

internal static class ActivityReminderPreferenceEndpoints
{
    internal static void MapActivityReminderPreferences(this RouteGroupBuilder group)
    {
        group.MapGet("/me/reminder-preference", ReadAsync);
        group.MapPut("/me/reminder-preference", SaveAsync);
    }

    private static async Task<IResult> ReadAsync(ClaimsPrincipal user, ActivityDbContext db, CancellationToken ct)
    {
        var userId = user.GetUserId();
        var leadMinutes = await db.ActivityReminderPreferences.AsNoTracking().Where(row => row.UserId == userId)
            .Select(row => (int?)row.LeadMinutes).SingleOrDefaultAsync(ct);
        return Results.Ok(new { leadMinutes = leadMinutes ?? ActivityReminderPreference.DefaultLeadMinutes });
    }

    private static async Task<IResult> SaveAsync(PreferenceInput input, ClaimsPrincipal user, ActivityDbContext db, CancellationToken ct)
    {
        if (!ActivityReminderPreference.Supports(input.LeadMinutes))
            return ApiOperations.Error(400, "INVALID_REMINDER_LEAD_TIME", "Chọn mốc nhắc 15 hoặc 30 phút.");

        var userId = user.GetUserId();
        var preferences = db.ActivityReminderPreferences;
        var row = await preferences.FindAsync([userId], ct);
        if (row is null)
        {
            row = new ActivityReminderPreference { UserId = userId, LeadMinutes = input.LeadMinutes };
            preferences.Add(row);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException error) when (error.InnerException is SqlException { Number: 2601 or 2627 })
            {
                // Two devices can save a first preference at the same time.
                db.Entry(row).State = EntityState.Detached;
                await preferences.Where(current => current.UserId == userId)
                    .ExecuteUpdateAsync(update => update.SetProperty(current => current.LeadMinutes, input.LeadMinutes), ct);
            }
        }
        else
        {
            row.LeadMinutes = input.LeadMinutes;
            await db.SaveChangesAsync(ct);
        }

        return Results.Ok(new { leadMinutes = input.LeadMinutes });
    }

    private sealed record PreferenceInput(int LeadMinutes);
}
