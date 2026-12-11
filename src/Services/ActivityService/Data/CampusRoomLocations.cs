using ActivityService.Contracts;
using ActivityService.Models;
using ClubReportHub.Shared.Auth;
using Microsoft.EntityFrameworkCore;

namespace ActivityService.Data;

internal static class CampusRoomLocations
{
    internal const double RadiusMeters = 500;

    internal static async Task<Dictionary<string, ApplicationMapPoint>> ReadAsync(
        ActivityDbContext db, string campus, CancellationToken ct)
    {
        var locations = new Dictionary<string, ApplicationMapPoint>(StringComparer.OrdinalIgnoreCase);
        switch (campus)
        {
            case CampusCodes.HoChiMinh:
                locations.Add("Tòa Hồ Sen", new(10.8411276, 106.809883));
                locations.Add("Nhà Văn hóa", new(10.87534, 106.80003));
                break;
            case CampusCodes.Hanoi: locations.Add("", new(21.0124167, 105.5252892)); break;
            case CampusCodes.Danang: locations.Add("", new(15.9688859, 108.2608913)); break;
            case CampusCodes.CanTho: locations.Add("", new(10.01378, 105.732)); break;
            case CampusCodes.QuyNhon: locations.Add("", new(13.803885, 109.219148)); break;
        }
        var configured = await db.Set<CampusBookingLayout>().AsNoTracking()
            .Where(row => row.CampusCode == campus && row.Floor == ""
                && row.AttendanceLatitude != null && row.AttendanceLongitude != null)
            .Select(row => new { row.Building, Latitude = row.AttendanceLatitude!.Value, Longitude = row.AttendanceLongitude!.Value })
            .ToArrayAsync(ct);
        foreach (var row in configured)
            locations[row.Building] = new(row.Latitude, row.Longitude);
        return locations;
    }

    internal static async Task<ApplicationMapPoint?> ForRoomsAsync(
        ActivityDbContext db, string campus, int[] roomIds, CancellationToken ct)
    {
        var buildings = await db.Set<CampusVenue>().AsNoTracking()
            .Where(room => room.CampusCode == campus && roomIds.Contains(room.Id))
            .Select(room => room.Building).ToArrayAsync(ct);
        if (buildings.Length == 0 || buildings.Length != roomIds.Length) return null;
        var locations = await ReadAsync(db, campus, ct);
        var points = buildings.Select(building => locations.GetValueOrDefault(building ?? "")
            ?? locations.GetValueOrDefault("")).Distinct().ToArray();
        return points.Length == 1 ? points[0] : null;
    }
}
