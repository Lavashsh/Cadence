using Cadence.Worker.Metrics;
using Cadence.Worker.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cadence.Worker.Services;

public sealed class WorkerMaintenanceService(
    IServiceScopeFactory scopeFactory,
    ILogger<WorkerMaintenanceService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<WorkerDbContext>();
                    var now = DateTimeOffset.UtcNow;
                    var released = await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE worker_jobs
                        SET "Status" = 'Pending',
                            "LeaseExpiresAt" = NULL,
                            "LastUpdated" = {now},
                            "LastError" = 'Processing lease expired; awaiting message redelivery.'
                        WHERE "Status" = 'Processing'
                          AND "LeaseExpiresAt" <= {now}
                        """, stoppingToken);

                    if (released > 0)
                    {
                        var pending = await db.Jobs.CountAsync(job => job.Status != "Completed", stoppingToken);
                        WorkerMetrics.Pending.Set(pending);
                        logger.LogWarning("Released {ExpiredLeaseCount} expired worker leases", released);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Worker lease sweep failed; it will run again in {IntervalSeconds} seconds", SweepInterval.TotalSeconds);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The hosted service is stopping.
        }
    }
}
