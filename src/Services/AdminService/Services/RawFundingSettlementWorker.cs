using AdminService.Data;
using AdminService.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace AdminService.Services;

internal sealed class RawFundingSettlementWorker(IServiceScopeFactory scopes,
    ILogger<RawFundingSettlementWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await Sweep(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(error, "Could not check campus XP settlements. The next sweep will retry.");
            }
        }
    }

    internal async Task Sweep(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
        var sources = scope.ServiceProvider.GetRequiredService<RawFundingActivityClient>();
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var reservations = await db.Set<RawFundingReservation>().AsNoTracking()
            .Where(x => x.ClubId == 0 && x.Status == "RESERVED")
            .Select(x => new { x.Id, x.SourceKey }).ToArrayAsync(ct);
        foreach (var batch in reservations.Chunk(100))
        {
            var approved = (await sources.ApprovedReservations(batch.Select(x => x.Id).ToArray(), ct)).ToHashSet();
            foreach (var row in batch.Where(x => approved.Contains(x.Id)))
            {
                try
                {
                    var proof = await sources.Read(row.SourceKey, ct);
                    if (proof is not null) await RawFundingEndpoints.SettleVerified(row.Id, proof, db, configuration, ct);
                }
                catch (Exception error) when (!ct.IsCancellationRequested)
                {
                    logger.LogError(error, "Could not settle campus XP reservation {ReservationId}. The next sweep will retry.", row.Id);
                }
            }
        }
    }
}
