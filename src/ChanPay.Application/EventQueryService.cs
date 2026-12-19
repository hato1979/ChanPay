namespace ChanPay.Application;

public sealed record EventPage(IReadOnlyList<CreatedEvent> Items, string? NextCursor);
public enum EventQueryStatus { Success, Forbidden, InvalidInput, InvalidCursor, NotFound, Unavailable }
public sealed record EventQueryResult(EventQueryStatus Status, EventPage? Page = null, CreatedEvent? Event = null);

/// <summary>Reads event codes for authorized event participants and administrators.</summary>
public interface IEventQueryStore
{
    /// <summary>Returns a page of events; a cursor must be opaque, integrity-protected and scoped to the actor.</summary>
    Task<EventQueryResult> GetPageAsync(string actorId, int pageSize, string? cursor, CancellationToken cancellationToken);
    Task<CreatedEvent?> GetByIdAsync(string eventId, CancellationToken cancellationToken);
}

public sealed class EventQueryService(IEventQueryStore store)
{
    public Task<EventQueryResult> GetPageAsync(SessionPrincipal actor, int pageSize = 20, string? cursor = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (actor.Kind != SessionPrincipalKind.Admin || actor.ActorId != "admin" || actor.EventId is not null || actor.Number is not null)
            return Task.FromResult(new EventQueryResult(EventQueryStatus.Forbidden));
        if (pageSize is < 1 or > 100 || cursor is not null && string.IsNullOrWhiteSpace(cursor))
            return Task.FromResult(new EventQueryResult(EventQueryStatus.InvalidInput));
        return store.GetPageAsync(actor.ActorId, pageSize, cursor, cancellationToken);
    }

    public async Task<EventQueryResult> GetByIdAsync(SessionPrincipal actor, string eventId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var admin = actor.Kind == SessionPrincipalKind.Admin && actor.ActorId == "admin" && actor.EventId is null && actor.Number is null;
        var bankEmployee = actor.Kind == SessionPrincipalKind.Person && actor.BankRole && actor.EventId == eventId;
        if (string.IsNullOrWhiteSpace(eventId))
            return new EventQueryResult(EventQueryStatus.InvalidInput);
        if (!admin && !bankEmployee)
            return new EventQueryResult(EventQueryStatus.Forbidden);
        var item = await store.GetByIdAsync(eventId, cancellationToken).ConfigureAwait(false);
        return item is null
            ? new EventQueryResult(EventQueryStatus.NotFound)
            : new EventQueryResult(EventQueryStatus.Success, Event: item);
    }
}
