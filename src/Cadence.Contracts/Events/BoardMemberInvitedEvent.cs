namespace Cadence.Contracts.Events;

public sealed record BoardMemberInvitedEvent(
    Guid EventId,
    Guid BoardId,
    string BoardName,
    Guid RecipientUserId,
    Guid InvitedByUserId,
    Guid CorrelationId,
    DateTimeOffset OccurredAt);
