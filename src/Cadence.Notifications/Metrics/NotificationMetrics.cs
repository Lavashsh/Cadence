using Prometheus;

namespace Cadence.Notifications.Metrics;

public static class NotificationMetrics
{
    public static readonly Counter Created = Prometheus.Metrics.CreateCounter(
        "cadence_notifications_created_total", "Personal notifications created from events.");
}
