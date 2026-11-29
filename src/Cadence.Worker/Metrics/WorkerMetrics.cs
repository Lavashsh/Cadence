using Prometheus;

namespace Cadence.Worker.Metrics;

public static class WorkerMetrics
{
    public static readonly Counter Processed = Prometheus.Metrics.CreateCounter("cadence_worker_events_processed_total", "Task events processed by the worker.");
    public static readonly Gauge Pending = Prometheus.Metrics.CreateGauge("cadence_tasks_pending_total", "Worker jobs that have not reached the completed state.");
    public static readonly Histogram Duration = Prometheus.Metrics.CreateHistogram("cadence_worker_job_duration_seconds", "Time spent processing a task event.");
}
