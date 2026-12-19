using System.Numerics;
using ChanPay.Domain;

namespace ChanPay.Application;

public sealed record HistoryParty(string Number, string Name);
public sealed record HistoryItem(string Id, TransactionKind Kind, DateTimeOffset OccurredAt, BigInteger Amount,
    HistoryParty? Source, HistoryParty? Destination, bool Reversed, string? OriginalTransactionId);
public sealed record HistoryPage(IReadOnlyList<HistoryItem> Items, string? NextCursor);
public enum HistoryQueryStatus { Success, InvalidInput, Forbidden, NotFound, InvalidCursor, Unavailable }
public sealed record HistoryQueryResult(HistoryQueryStatus Status, HistoryPage? Page = null);
public sealed record HistoryQuery(string ActorId, string EventId, string? AccountNumber, int PageSize, string? Cursor);

/// <summary>Reads event-scoped history and current account permissions.</summary>
public interface IHistoryQueryStore
{
    Task<SessionAccount?> GetAccountAsync(string number, CancellationToken cancellationToken);

    /// <summary>
    /// Returns only entries from the specified event and, when provided, involving the specified
    /// account, ordered by occurrence time descending and ID descending. Cursors must be opaque,
    /// integrity-protected and bound to actor, event and account; reject a cursor used with different
    /// query conditions. Include every transaction kind and return NotFound for a nonexistent event.
    /// </summary>
    Task<HistoryQueryResult> QueryAsync(HistoryQuery query, CancellationToken cancellationToken);
}

public sealed class HistoryQueryService(IHistoryQueryStore store)
{
    public async Task<HistoryQueryResult> GetAsync(SessionPrincipal actor, string eventId, string? accountNumber,
        int pageSize = 20, string? cursor = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(eventId) || accountNumber is not null && string.IsNullOrWhiteSpace(accountNumber) ||
            pageSize is < 1 or > 100 || cursor is not null && string.IsNullOrWhiteSpace(cursor))
            return new(HistoryQueryStatus.InvalidInput);

        var admin = actor.Kind == SessionPrincipalKind.Admin && actor.ActorId == "admin" && actor.EventId is null && actor.Number is null;
        if (!admin)
        {
            if (actor.EventId != eventId || string.IsNullOrWhiteSpace(actor.Number) ||
                actor.Kind is not (SessionPrincipalKind.Person or SessionPrincipalKind.Business))
                return new(HistoryQueryStatus.Forbidden);
            var current = await store.GetAccountAsync(actor.Number, cancellationToken);
            if (current is null || current.EventId != eventId || current.Number != actor.Number ||
                current.Kind is not (AccountKind.Person or AccountKind.Business) ||
                (current.Kind == AccountKind.Person ? SessionPrincipalKind.Person : SessionPrincipalKind.Business) != actor.Kind)
                return new(HistoryQueryStatus.Forbidden);
            var ownAccount = accountNumber == actor.Number;
            if (!ownAccount && (current.Kind != AccountKind.Person || !current.BankRole))
                return new(HistoryQueryStatus.Forbidden);
        }

        if (accountNumber is not null)
        {
            var target = await store.GetAccountAsync(accountNumber, cancellationToken);
            if (target is null || target.EventId != eventId)
                return new(HistoryQueryStatus.NotFound);
        }
        return await store.QueryAsync(new HistoryQuery(actor.ActorId, eventId, accountNumber, pageSize, cursor), cancellationToken);
    }
}
