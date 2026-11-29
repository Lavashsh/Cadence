using Prometheus;

namespace Cadence.Api.Metrics;

public static class ApiMetrics
{
    public static readonly Counter TasksCreated = Prometheus.Metrics.CreateCounter("cadence_tasks_created_total", "Tasks created through the REST API.");
    public static readonly Counter TasksUpdated = Prometheus.Metrics.CreateCounter("cadence_tasks_updated_total", "Tasks updated through the REST API.");
    public static readonly Counter TasksMoved = Prometheus.Metrics.CreateCounter("cadence_tasks_moved_total", "Tasks moved through the REST API.");
    public static readonly Counter TasksDeleted = Prometheus.Metrics.CreateCounter("cadence_tasks_deleted_total", "Tasks deleted through the REST API.");
}
