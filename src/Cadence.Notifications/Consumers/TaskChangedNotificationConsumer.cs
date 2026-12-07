using Cadence.Contracts.Events;
using Cadence.Notifications.Hubs;
using Cadence.Notifications.Persistence;
using Cadence.Notifications.Metrics;
using Cadence.Notifications.Diagnostics;
using MassTransit;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;

namespace Cadence.Notifications.Consumers;

public sealed class TaskChangedNotificationConsumer(
    NotificationDbContext db,
    IHubContext<NotificationsHub> hub,
    ILogger<TaskChangedNotificationConsumer> logger) : IConsumer<TaskChangedEvent>
{
    public async Task Consume(ConsumeContext<TaskChangedEvent> context)
    {
        var message = context.Message;
        using var logScope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["CorrelationId"] = message.CorrelationId,
            ["EventId"] = message.EventId,
            ["TraceId"] = Activity.Current?.TraceId.ToString() ?? string.Empty,
            ["SpanId"] = Activity.Current?.SpanId.ToString() ?? string.Empty
        });
        if (message.AssigneeId is not Guid recipient || recipient == message.ActorId
            || message.Action is not ("Created" or "Updated")) return;

        var title = message.Action == "Created" ? "Новая задача" : "Задача обновлена";
        var body = message.Action == "Created"
            ? $"Вам назначена задача «{message.Title}»."
            : $"Обновлена назначенная вам задача «{message.Title}».";
        var targetUrl = $"/boards/{message.BoardId}";
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO notifications ("Id", "EventId", "UserId", "BoardId", "TaskId", "Title", "Message", "TargetUrl", "CreatedAt")
            VALUES ({Guid.NewGuid()}, {message.EventId}, {recipient}, {message.BoardId}, {message.TaskId}, {title}, {body}, {targetUrl}, {message.OccurredAt})
            ON CONFLICT ("EventId") DO NOTHING
            """, context.CancellationToken);
        if (inserted > 0) NotificationMetrics.Created.Inc();
        var notification = await db.Notifications.AsNoTracking().SingleAsync(
            item => item.EventId == message.EventId, context.CancellationToken);

        using (NotificationActivities.Source.StartActivity("signalr.notification.send"))
            await hub.Clients.Group($"user:{recipient:D}").SendAsync("NotificationReceived", ToDto(notification), context.CancellationToken);
        logger.LogInformation("Delivered notification {NotificationId} to user {UserId}", notification.Id, recipient);
    }

    private static object ToDto(Notification item) => new
    {
        id = item.Id, title = item.Title, message = item.Message, targetUrl = item.TargetUrl,
        createdAt = item.CreatedAt, readAt = item.ReadAt
    };
}
