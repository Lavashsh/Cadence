using Cadence.Worker.Consumers;
using Cadence.Worker.Services;
using Cadence.Worker.Persistence;
using MassTransit;
using MassTransit.Logging;
using Microsoft.EntityFrameworkCore;
using Prometheus;
using System.Diagnostics;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Npgsql;
using Serilog;
using LogContext = Serilog.Context.LogContext;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog((context, _, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .Enrich.WithProperty("ServiceName", "cadence-worker")
    .WriteTo.Console(new Serilog.Formatting.Json.JsonFormatter(renderMessage: true)));

var otlpEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("cadence-worker"))
    .WithTracing(tracing =>
    {
        tracing.AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddNpgsql()
            .AddSource(DiagnosticHeaders.DefaultListenerName);
        if (Uri.TryCreate(otlpEndpoint, UriKind.Absolute, out var endpoint))
            tracing.AddOtlpExporter(options =>
            {
                options.Endpoint = endpoint;
                options.Protocol = OtlpExportProtocol.Grpc;
            });
    });

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("ConnectionStrings:Default is required.");
builder.Services.AddDbContext<WorkerDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddHealthChecks().AddDbContextCheck<WorkerDbContext>(tags: ["ready"]);
builder.Services.AddHostedService<WorkerMaintenanceService>();
builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<TaskChangedConsumer>();
    x.UsingRabbitMq((context, cfg) =>
    {
        var host = new Uri(builder.Configuration["RabbitMq:Host"] ?? "amqp://rabbitmq:5672");
        cfg.Host(host, settings =>
        {
            settings.Username(builder.Configuration["RabbitMq:Username"] ?? "cadence");
            settings.Password(builder.Configuration["RabbitMq:Password"] ?? "cadence-local-password");
        });
        cfg.ReceiveEndpoint("cadence.worker.task-changed", endpoint =>
        {
            endpoint.ConcurrentMessageLimit = 1;
            endpoint.UseMessageRetry(retry => retry.Intervals(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)));
            endpoint.ConfigureConsumer<TaskChangedConsumer>(context);
        });
    });
});

var app = builder.Build();
app.Use(async (context, next) =>
{
    var supplied = context.Request.Headers["X-Correlation-ID"].FirstOrDefault();
    var correlationId = Guid.TryParse(supplied, out var parsed) ? parsed : Guid.NewGuid();
    context.Response.Headers["X-Correlation-ID"] = correlationId.ToString("D");
    var activity = Activity.Current;
    using (LogContext.PushProperty("CorrelationId", correlationId))
    using (LogContext.PushProperty("TraceId", activity?.TraceId.ToString() ?? context.TraceIdentifier))
    using (LogContext.PushProperty("SpanId", activity?.SpanId.ToString() ?? string.Empty))
        await next();
});
app.UseHttpMetrics();
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
app.MapMetrics();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<WorkerDbContext>();
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS worker_jobs (
            "Id" uuid PRIMARY KEY,
            "EventId" uuid NOT NULL UNIQUE,
            "TaskId" uuid NOT NULL,
            "Action" varchar(40) NOT NULL,
            "Status" varchar(20) NOT NULL,
            "Attempts" integer NOT NULL,
            "LeaseExpiresAt" timestamptz NULL,
            "LastUpdated" timestamptz NOT NULL,
            "LastError" varchar(2000) NULL
        );
        CREATE INDEX IF NOT EXISTS "IX_worker_jobs_Status_LeaseExpiresAt" ON worker_jobs ("Status", "LeaseExpiresAt");
        """);
}

await app.RunAsync();
