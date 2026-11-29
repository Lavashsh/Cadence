using System.Text.Json;
using Cadence.Contracts.Events;
using Cadence.Infrastructure.Persistence;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace Cadence.Api.Messaging;

public sealed class OutboxPublisherService(
    IServiceScopeFactory scopeFactory,
    ILogger<OutboxPublisherService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var hadMessage = false;
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<CadenceDbContext>();
                var pending = await db.OutboxMessages
                    .Where(x => x.PublishedAt == null)
                    .OrderBy(x => x.CreatedAt)
                    .FirstOrDefaultAsync(stoppingToken);
                if (pending is not null)
                {
                    hadMessage = true;
                    var publishEndpoint = scope.ServiceProvider.GetRequiredService<IPublishEndpoint>();
                    try
                    {
                        await PublishAsync(publishEndpoint, pending, stoppingToken);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                    {
                        pending.Attempts++;
                        pending.LastError = exception.Message.Length <= 2000 ? exception.Message : exception.Message[..2000];
                        await db.SaveChangesAsync(stoppingToken);
                        throw;
                    }
                    pending.PublishedAt = DateTimeOffset.UtcNow;
                    pending.Attempts++;
                    pending.LastError = null;
                    await db.SaveChangesAsync(stoppingToken);
                    logger.LogInformation("Published outbox event {EventType} {EventId}", pending.EventType, pending.Id);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Outbox delivery failed; the event will be retried.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }

            if (!hadMessage) await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    private static Task PublishAsync(IPublishEndpoint publishEndpoint, OutboxMessage message, CancellationToken ct) => message.EventType switch
    {
        nameof(TaskChangedEvent) => publishEndpoint.Publish(
            JsonSerializer.Deserialize<TaskChangedEvent>(message.Payload)!, ct),
        nameof(BoardMemberInvitedEvent) => publishEndpoint.Publish(
            JsonSerializer.Deserialize<BoardMemberInvitedEvent>(message.Payload)!, ct),
        _ => throw new InvalidOperationException($"Unsupported outbox event type: {message.EventType}")
    };
}
