using System.Text.Json;
using Cadence.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;

namespace Cadence.Api.Messaging;

public sealed class OutboxMessageWriter(CadenceDbContext db, IHttpContextAccessor httpContextAccessor)
{
    public Guid CorrelationId
    {
        get
        {
            var value = httpContextAccessor.HttpContext?.Items["CorrelationId"];
            return value is Guid id ? id : Guid.NewGuid();
        }
    }

    public void Enqueue<T>(T message) where T : class => db.OutboxMessages.Add(new OutboxMessage
    {
        EventType = typeof(T).Name,
        Payload = JsonSerializer.Serialize(message)
    });
}
