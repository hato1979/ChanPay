using System.Text.Json;
using ChanPay.Domain;

namespace ChanPay.Application;

public enum OperationState { Succeeded, Rejected }
public enum OperationAccess { Admin, Bank, Store }
public enum OperationQueryStatus { Found, NotFound, Forbidden, InvalidInput, Unavailable }
public sealed record SettledOperation(string ActorId, string? EventId, OperationAccess Access, OperationState State, int HttpStatus, JsonElement Result);
public sealed record OperationQueryResult(OperationQueryStatus Status, SettledOperation? Operation = null);

/// <summary>Reads durable settled operation results and current account permissions.</summary>
public interface IOperationQueryStore
{
    /// <summary>
    /// Returns the original endpoint's status and JSON response body as stored at commit time, not an
    /// internal decision wrapper or a reconstruction from current balances. A missing result does not
    /// prove that the original request did not commit or is not in flight.
    /// </summary>
    Task<SettledOperation?> FindAsync(string actorId, Guid operationKey, CancellationToken cancellationToken);
    Task<SessionAccount?> GetAccountAsync(string number, CancellationToken cancellationToken);
}

public sealed class OperationQueryService(IOperationQueryStore store)
{
    public async Task<OperationQueryResult> GetAsync(SessionPrincipal actor, Guid key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (key == Guid.Empty || string.IsNullOrWhiteSpace(actor.ActorId)) return new(OperationQueryStatus.InvalidInput);
        var admin = actor.Kind == SessionPrincipalKind.Admin && actor.ActorId == "admin" && actor.EventId is null && actor.Number is null;
        SessionAccount? account = null;
        if (!admin)
        {
            if (string.IsNullOrWhiteSpace(actor.EventId) || string.IsNullOrWhiteSpace(actor.Number) ||
                actor.Kind is not (SessionPrincipalKind.Person or SessionPrincipalKind.Business)) return new(OperationQueryStatus.Forbidden);
            account = await store.GetAccountAsync(actor.Number, cancellationToken);
            if (account is null || account.EventId != actor.EventId || account.Number != actor.Number ||
                account.Kind is not (AccountKind.Person or AccountKind.Business) ||
                (account.Kind == AccountKind.Person ? SessionPrincipalKind.Person : SessionPrincipalKind.Business) != actor.Kind)
                return new(OperationQueryStatus.Forbidden);
        }

        var operation = await store.FindAsync(actor.ActorId, key, cancellationToken);
        if (operation is null) return new(OperationQueryStatus.NotFound);
        if (operation.ActorId != actor.ActorId) return new(OperationQueryStatus.Unavailable);
        if (!admin && (operation.EventId != actor.EventId ||
            operation.Access == OperationAccess.Bank && (account!.Kind != AccountKind.Person || !account.BankRole) ||
            operation.Access == OperationAccess.Store && account!.Kind != AccountKind.Business ||
            operation.Access == OperationAccess.Admin)) return new(OperationQueryStatus.Forbidden);
        if (operation.State is not (OperationState.Succeeded or OperationState.Rejected) ||
            operation.Access is not (OperationAccess.Admin or OperationAccess.Bank or OperationAccess.Store) ||
            operation.Result.ValueKind == JsonValueKind.Undefined ||
            operation.State == OperationState.Succeeded &&
                (operation.HttpStatus is not (200 or 201) || operation.Result.ValueKind == JsonValueKind.Null) ||
            operation.State == OperationState.Rejected && operation.HttpStatus is not (>= 400 and < 500))
            return new(OperationQueryStatus.Unavailable);
        return new(OperationQueryStatus.Found, operation);
    }
}
