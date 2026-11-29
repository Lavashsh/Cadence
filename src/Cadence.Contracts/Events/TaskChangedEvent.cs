namespace Cadence.Contracts.Events;

public sealed record TaskChangedEvent(
    Guid EventId,
    Guid TaskId,
    Guid BoardId,
    string Title,
    Guid? AssigneeId,
    Guid ActorId,
    Guid CorrelationId,
    string Action,
    DateTimeOffset OccurredAt);
