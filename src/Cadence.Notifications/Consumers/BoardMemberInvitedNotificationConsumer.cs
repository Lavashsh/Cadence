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

public sealed class BoardMemberInvitedNotificationConsumer(
    NotificationDbContext db,
    IHubContext<NotificationsHub> hub,
    ILogger<BoardMemberInvitedNotificationConsumer> logger) : IConsumer<BoardMemberInvitedEvent>
{
    public async Task Consume(ConsumeContext<BoardMemberInvitedEvent> context)
    {
        var message = context.Message;
        using var logScope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["CorrelationId"] = message.CorrelationId,
            ["EventId"] = message.EventId,
            ["TraceId"] = Activity.Current?.TraceId.ToString() ?? string.Empty,
            ["SpanId"] = Activity.Current?.SpanId.ToString() ?? string.Empty
        });
        var title = "Приглашение в команду";
        var body = $"Вас пригласили на доску «{message.BoardName}».";
        var targetUrl = $"/boards/{message.BoardId}";
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO notifications ("Id", "EventId", "UserId", "BoardId", "Title", "Message", "TargetUrl", "CreatedAt")
            VALUES ({Guid.NewGuid()}, {message.EventId}, {message.RecipientUserId}, {message.BoardId}, {title}, {body}, {targetUrl}, {message.OccurredAt})
            ON CONFLICT ("EventId") DO NOTHING
            """, context.CancellationToken);
        if (inserted > 0) NotificationMetrics.Created.Inc();
        var notification = await db.Notifications.AsNoTracking().SingleAsync(
            item => item.EventId == message.EventId, context.CancellationToken);

        using (NotificationActivities.Source.StartActivity("signalr.board-invitation.send"))
            await hub.Clients.Group($"user:{message.RecipientUserId:D}").SendAsync("NotificationReceived", ToDto(notification), context.CancellationToken);
        logger.LogInformation("Delivered board invitation {NotificationId} to user {UserId}", notification.Id, message.RecipientUserId);
    }

    private static object ToDto(Notification item) => new
    {
        id = item.Id, title = item.Title, message = item.Message, targetUrl = item.TargetUrl,
        createdAt = item.CreatedAt, readAt = item.ReadAt
    };
}
