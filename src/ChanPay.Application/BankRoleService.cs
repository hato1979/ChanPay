using System.Security.Cryptography;
using System.Text;
using ChanPay.Domain;

namespace ChanPay.Application;

public enum BankRoleOutcome { Updated, Rejected, OutcomeUnknown }
public enum BankRoleError { InvalidInput, Forbidden, AccountNotFound, WrongAccountKind, IdempotencyConflict, StoreUnavailable }
public sealed record BankRoleDecision(string RequestHash, bool? Enabled, BankRoleError? Error);
public sealed record BankRoleResult(BankRoleOutcome Outcome, bool? Enabled = null, BankRoleError? Error = null, bool Replayed = false);
public sealed record BankRoleAccount(string EventId, string Number, AccountKind Kind, bool Enabled, string Version);
public sealed record BankRoleSnapshot(BankRoleAccount? Actor, BankRoleAccount? Target, BankRoleDecision? Operation);
public sealed record BankRoleRead(string ActorId, string EventId, string TargetNumber, Guid OperationKey, string? ActorNumber);
public sealed record BankRoleWrite(BankRoleRead Read, string RequestHash, BankRoleAccount? Actor, BankRoleAccount? Target, bool? Enabled, BankRoleError? Rejection);
public enum BankRoleCommitStatus { Committed, ConditionFailed, OutcomeUnknown }
public sealed record BankRoleCommit(BankRoleCommitStatus Status, BankRoleDecision? Decision);

/// <summary>Provides atomic, conditional persistence for bank-role changes.</summary>
public interface IBankRoleStore
{
    /// <summary>A null snapshot indicates an unavailable read, not an absent target or operation.</summary>
    Task<BankRoleSnapshot?> ReadAsync(BankRoleRead request, CancellationToken cancellationToken);

    /// <summary>
    /// In one transaction validates the actor's current permission and version and the target's
    /// identity and version, updates the target where applicable, and stores the operation decision.
    /// The permanent actor/key operation namespace is shared with every other update type. If actor
    /// and target are the same account their conditions and changes are combined into one write.
    /// Store the original endpoint HTTP status and JSON response body atomically for operation queries.
    /// A replay is returned only after current actor authorization is checked. A changed condition
    /// commits nothing; an ambiguous result is OutcomeUnknown. A rejection writes only its decision.
    /// </summary>
    Task<BankRoleCommit> CommitAsync(BankRoleWrite request, CancellationToken cancellationToken);
}

/// <summary>Changes bank permission using an authenticated principal and current account data.</summary>
public sealed class BankRoleService(IBankRoleStore store)
{
    public async Task<BankRoleResult> SetAsync(SessionPrincipal actor, Guid key, string eventId, string targetNumber, bool enabled, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (key == Guid.Empty || string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(targetNumber))
            return new(BankRoleOutcome.Rejected, Error: BankRoleError.InvalidInput);
        var admin = actor.Kind == SessionPrincipalKind.Admin && actor.ActorId == "admin" && actor.EventId is null && actor.Number is null;
        if (!admin && (actor.Kind != SessionPrincipalKind.Person || actor.EventId != eventId || string.IsNullOrWhiteSpace(actor.Number)))
            return new(BankRoleOutcome.Rejected, Error: BankRoleError.Forbidden);

        var read = new BankRoleRead(actor.ActorId, eventId, targetNumber, key, admin ? null : actor.Number);
        var fields = new[] { "bank-role-v1", actor.ActorId, eventId, targetNumber, enabled ? "true" : "false" };
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(fields.Select(value => $"{Encoding.UTF8.GetByteCount(value)}:{value}")))));
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var snapshot = await store.ReadAsync(read, cancellationToken);
            if (snapshot is null) return new(BankRoleOutcome.OutcomeUnknown, Error: BankRoleError.StoreUnavailable);
            if (!admin && (snapshot.Actor is null || snapshot.Actor.EventId != eventId || snapshot.Actor.Number != actor.Number ||
                           snapshot.Actor.Kind != AccountKind.Person || !snapshot.Actor.Enabled))
                return new(BankRoleOutcome.Rejected, Error: BankRoleError.Forbidden);
            var existing = Resolve(snapshot.Operation, hash);
            if (existing is not null) return existing;

            var target = snapshot.Target;
            var error = target is null || target.EventId != eventId || target.Number != targetNumber
                ? BankRoleError.AccountNotFound
                : target.Kind != AccountKind.Person ? BankRoleError.WrongAccountKind : (BankRoleError?)null;
            var request = new BankRoleWrite(read, hash, snapshot.Actor, target, error is null ? enabled : null, error);
            var commit = await store.CommitAsync(request, cancellationToken);
            if (commit.Status == BankRoleCommitStatus.ConditionFailed) continue;
            if (commit.Status == BankRoleCommitStatus.Committed)
                return Resolve(commit.Decision, hash) is { } result ? result with { Replayed = false } : new(BankRoleOutcome.OutcomeUnknown, Error: BankRoleError.StoreUnavailable);
            return new(BankRoleOutcome.OutcomeUnknown, Error: BankRoleError.StoreUnavailable);
        }
        return new(BankRoleOutcome.OutcomeUnknown, Error: BankRoleError.StoreUnavailable);
    }

    private static BankRoleResult? Resolve(BankRoleDecision? decision, string hash)
    {
        if (decision is null) return null;
        if (decision.RequestHash != hash) return new(BankRoleOutcome.Rejected, Error: BankRoleError.IdempotencyConflict);
        if (decision.Enabled is not null && decision.Error is null) return new(BankRoleOutcome.Updated, decision.Enabled, Replayed: true);
        if (decision.Error is not null && decision.Enabled is null) return new(BankRoleOutcome.Rejected, Error: decision.Error, Replayed: true);
        return new(BankRoleOutcome.OutcomeUnknown, Error: BankRoleError.StoreUnavailable);
    }
}
