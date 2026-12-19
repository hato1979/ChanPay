using System.Security.Cryptography;
using System.Text;
using ChanPay.Domain;

namespace ChanPay.Application;

public sealed record CreatedEvent(string EventId, string Code);

public enum EventCreationStatus { Created, DuplicateCode, IdempotencyConflict, Forbidden, InvalidInput, OutcomeUnknown }

public sealed record EventCreationResult(EventCreationStatus Status, CreatedEvent? Event = null, bool Replayed = false);

public sealed record EventCreationRequest(string ActorId, Guid OperationKey, string Code, string RequestHash, string ProposedEventId);

/// <summary>Atomically creates an event and its permanent operation decision.</summary>
public interface IEventCreationStore
{
    /// <summary>
    /// Atomically checks the operation key and normalized code, then stores either the new event and
    /// successful operation or the duplicate-code decision. Operation keys share the actor/key namespace
    /// across all update types. An existing actor/key with the same hash returns its stored decision;
    /// a different hash returns IdempotencyConflict. Store the original endpoint HTTP status and JSON
    /// response body atomically for operation queries. The persisted code must be compared on a code-hash
    /// collision; a collision is an internal error, not DuplicateCode.
    /// A timeout or any ambiguous commit result returns OutcomeUnknown, never a definite rejection.
    /// </summary>
    Task<EventCreationResult> CreateAsync(EventCreationRequest request, CancellationToken cancellationToken);
}

public sealed class EventCreationService(IEventCreationStore store)
{
    public Task<EventCreationResult> CreateAsync(
        SessionPrincipal actor, Guid operationKey, string? code, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (actor.Kind != SessionPrincipalKind.Admin || actor.ActorId != "admin" || actor.EventId is not null || actor.Number is not null)
            return Task.FromResult(new EventCreationResult(EventCreationStatus.Forbidden));
        var normalized = IdentifierCalculator.NormalizeEventCode(code);
        if (operationKey == Guid.Empty || !normalized.IsSuccess)
            return Task.FromResult(new EventCreationResult(EventCreationStatus.InvalidInput));

        var value = normalized.Value.Value;
        var hashInput = $"event-create-v1:{Encoding.UTF8.GetByteCount(value)}:{value}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput)));
        return store.CreateAsync(new EventCreationRequest(actor.ActorId, operationKey, value, hash, Guid.NewGuid().ToString("D")), cancellationToken);
    }
}
