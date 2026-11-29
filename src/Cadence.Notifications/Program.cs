using System.Text;
using Cadence.Notifications.Consumers;
using Cadence.Notifications.Hubs;
using Cadence.Notifications.Persistence;
using MassTransit;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Prometheus;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.Configure(options => options.ActivityTrackingOptions = ActivityTrackingOptions.TraceId | ActivityTrackingOptions.SpanId | ActivityTrackingOptions.ParentId);
builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);
builder.Services.AddControllers();
builder.Services.AddSignalR();

var jwtKey = builder.Configuration["Jwt:Key"] ?? throw new InvalidOperationException("Jwt:Key is required.");
if (Encoding.UTF8.GetByteCount(jwtKey) < 32)
    throw new InvalidOperationException("Jwt:Key must contain at least 32 UTF-8 bytes.");
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            var token = context.Request.Query["access_token"];
            if (!string.IsNullOrEmpty(token) && context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                context.Token = token;
            return Task.CompletedTask;
        }
    };
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidIssuer = builder.Configuration["Jwt:Issuer"] ?? "Cadence",
        ValidateAudience = true,
        ValidAudience = builder.Configuration["Jwt:Audience"] ?? "Cadence.Client",
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromSeconds(30)
    };
});
builder.Services.AddAuthorization();

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("ConnectionStrings:Default is required.");
builder.Services.AddDbContext<NotificationDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddHealthChecks().AddDbContextCheck<NotificationDbContext>();
builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<TaskChangedNotificationConsumer>();
    x.AddConsumer<BoardMemberInvitedNotificationConsumer>();
    x.UsingRabbitMq((context, cfg) =>
    {
        var host = new Uri(builder.Configuration["RabbitMq:Host"] ?? "amqp://rabbitmq:5672");
        cfg.Host(host, settings =>
        {
            settings.Username(builder.Configuration["RabbitMq:Username"] ?? "cadence");
            settings.Password(builder.Configuration["RabbitMq:Password"] ?? "cadence-local-password");
        });
        cfg.ReceiveEndpoint("cadence.notifications.task-changed", endpoint =>
        {
            endpoint.UseMessageRetry(retry => retry.Intervals(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)));
            endpoint.ConfigureConsumer<TaskChangedNotificationConsumer>(context);
        });
        cfg.ReceiveEndpoint("cadence.notifications.member-invited", endpoint =>
        {
            endpoint.UseMessageRetry(retry => retry.Intervals(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)));
            endpoint.ConfigureConsumer<BoardMemberInvitedNotificationConsumer>(context);
        });
    });
});

var app = builder.Build();
app.Use(async (context, next) =>
{
    var supplied = context.Request.Headers["X-Correlation-ID"].FirstOrDefault();
    var correlationId = Guid.TryParse(supplied, out var parsed) ? parsed : Guid.NewGuid();
    context.Response.Headers["X-Correlation-ID"] = correlationId.ToString("D");
    using (app.Logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = correlationId }))
        await next();
});
app.UseHttpMetrics();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapHub<NotificationsHub>("/hubs/notifications");
app.MapHealthChecks("/health");
app.MapHealthChecks("/ready");
app.MapMetrics();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS notifications (
            "Id" uuid PRIMARY KEY,
            "EventId" uuid NOT NULL UNIQUE,
            "UserId" uuid NOT NULL,
            "BoardId" uuid NOT NULL,
            "TaskId" uuid NULL,
            "Title" varchar(160) NOT NULL,
            "Message" varchar(500) NOT NULL,
            "TargetUrl" varchar(300) NOT NULL,
            "CreatedAt" timestamptz NOT NULL,
            "ReadAt" timestamptz NULL
        );
        CREATE INDEX IF NOT EXISTS "IX_notifications_UserId_CreatedAt" ON notifications ("UserId", "CreatedAt");
        """);
}

await app.RunAsync();

public partial class Program { }
