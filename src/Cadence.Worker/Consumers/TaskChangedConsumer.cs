using Cadence.Contracts.Events;
using Cadence.Worker.Persistence;
using Cadence.Worker.Metrics;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;

namespace Cadence.Worker.Consumers;

public sealed class TaskChangedConsumer(WorkerDbContext db, ILogger<TaskChangedConsumer> logger)
    : IConsumer<TaskChangedEvent>
{
    public async Task Consume(ConsumeContext<TaskChangedEvent> context)
    {
        var stopwatch = Stopwatch.StartNew();
        var message = context.Message;
        using var logScope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["CorrelationId"] = message.CorrelationId,
            ["EventId"] = message.EventId,
            ["TraceId"] = Activity.Current?.TraceId.ToString() ?? string.Empty,
            ["SpanId"] = Activity.Current?.SpanId.ToString() ?? string.Empty
        });
        var now = DateTimeOffset.UtcNow;
        var leaseExpiresAt = now.AddSeconds(30);
        var claimed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worker_jobs ("Id", "EventId", "TaskId", "Action", "Status", "Attempts", "LeaseExpiresAt", "LastUpdated")
            VALUES ({Guid.NewGuid()}, {message.EventId}, {message.TaskId}, {message.Action}, 'Processing', 1, {leaseExpiresAt}, {now})
            ON CONFLICT ("EventId") DO UPDATE
            SET "Status" = 'Processing',
                "Attempts" = worker_jobs."Attempts" + 1,
                "LeaseExpiresAt" = {leaseExpiresAt},
                "LastUpdated" = {now},
                "LastError" = NULL
            WHERE worker_jobs."Status" <> 'Completed'
              AND (worker_jobs."LeaseExpiresAt" IS NULL OR worker_jobs."LeaseExpiresAt" <= {now})
            """, context.CancellationToken);

        var job = await db.Jobs.SingleAsync(x => x.EventId == message.EventId, context.CancellationToken);
        if (claimed == 0 && job.Status == "Completed")
        {
            logger.LogInformation("Skipping duplicate event {EventId}", message.EventId);
            return;
        }
        if (claimed == 0)
        {
            throw new InvalidOperationException($"Job {job.Id} is leased until {job.LeaseExpiresAt:O}.");
        }

        try
        {
            // This is the asynchronous task-event processing stage; it is safe to retry by EventId.
            await Task.Delay(TimeSpan.FromMilliseconds(100), context.CancellationToken);
            job.Status = "Completed";
            job.LeaseExpiresAt = null;
            job.LastUpdated = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(context.CancellationToken);
            WorkerMetrics.Processed.Inc();
            WorkerMetrics.Duration.Observe(stopwatch.Elapsed.TotalSeconds);
            WorkerMetrics.Pending.Set(await db.Jobs.CountAsync(x => x.Status != "Completed", context.CancellationToken));
            logger.LogInformation("Processed {Action} event for task {TaskId} in {ElapsedMilliseconds} ms",
                message.Action, message.TaskId, 100);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            job.Status = "Failed";
            job.LeaseExpiresAt = null;
            job.LastError = exception.Message;
            job.LastUpdated = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(context.CancellationToken);
            WorkerMetrics.Pending.Set(await db.Jobs.CountAsync(x => x.Status != "Completed", context.CancellationToken));
            throw;
        }
    }
}
