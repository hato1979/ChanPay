using System.Numerics;
using ChanPay.Domain;

namespace ChanPay.Application;

public sealed record AccountDetails(string EventId, string Number, AccountKind Kind, string Name, BigInteger Balance, bool BankRole);
public sealed record AccountSummary(string Number, string Name);
public sealed record AccountPage(IReadOnlyList<AccountDetails> Items, string? NextCursor);
public enum AccountQueryStatus { Success, InvalidInput, Forbidden, NotFound, EventMismatch, InvalidCursor, Unavailable }
public sealed record AccountQueryResult(AccountQueryStatus Status, AccountDetails? Account = null, AccountSummary? Target = null, AccountPage? Page = null);
public sealed record AccountSearch(string ActorId, string EventId, string? Number, string? NormalizedName, int PageSize, string? Cursor);

/// <summary>Reads account records and their immutable event and name identities.</summary>
public interface IAccountQueryStore
{
    Task<AccountDetails?> GetAsync(string number, CancellationToken cancellationToken);
    Task<string?> FindEventIdAsync(string normalizedCode, CancellationToken cancellationToken);
    Task<AccountDetails?> FindByNameAsync(string eventId, string normalizedName, CancellationToken cancellationToken);

    /// <summary>
    /// Searches only within the given event and returns NotFound for a nonexistent event. A cursor
    /// must be opaque, integrity-protected and bound to actor, event and all search conditions.
    /// </summary>
    Task<AccountQueryResult> SearchAsync(AccountSearch search, CancellationToken cancellationToken);
}

/// <summary>Authorizes account and payment-target reads against current account permissions.</summary>
public sealed class AccountQueryService(IAccountQueryStore store)
{
    public async Task<AccountQueryResult> GetAsync(SessionPrincipal actor, string eventId, string number, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(number)) return new(AccountQueryStatus.InvalidInput);
        var authorization = await AuthorizeAsync(actor, eventId, cancellationToken);
        if (authorization is null) return new(AccountQueryStatus.Forbidden);
        var ownsAccount = !authorization.IsAdmin && authorization.Account!.Number == number;
        if (!authorization.IsAdmin && !authorization.IsBank && !ownsAccount) return new(AccountQueryStatus.Forbidden);
        var target = await store.GetAsync(number, cancellationToken);
        if (target is null || target.EventId != eventId) return new(AccountQueryStatus.NotFound);
        if (target.Number != number || !ValidAccount(target)) return new(AccountQueryStatus.Unavailable);
        return new(AccountQueryStatus.Success, Account: target with { BankRole = authorization.IsAdmin || authorization.IsBank ? target.BankRole : false });
    }

    public async Task<AccountQueryResult> PaymentTargetAsync(SessionPrincipal actor, string eventId, string? eventCode, string? name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var normalizedCode = IdentifierCalculator.NormalizeEventCode(eventCode);
        var normalizedName = IdentifierCalculator.NormalizeName(name);
        if (string.IsNullOrWhiteSpace(eventId) || !normalizedCode.IsSuccess || !normalizedName.IsSuccess)
            return new(AccountQueryStatus.InvalidInput);
        var authorization = await AuthorizeAsync(actor, eventId, cancellationToken);
        if (authorization?.Account?.Kind != AccountKind.Business) return new(AccountQueryStatus.Forbidden);
        var targetEvent = await store.FindEventIdAsync(normalizedCode.Value.Value, cancellationToken);
        if (targetEvent is null) return new(AccountQueryStatus.NotFound);
        if (targetEvent != eventId) return new(AccountQueryStatus.EventMismatch);
        var target = await store.FindByNameAsync(eventId, normalizedName.Value.Value, cancellationToken);
        if (target is not null && (target.EventId != eventId || !ValidAccount(target) ||
            !string.Equals(IdentifierCalculator.NormalizeName(target.Name).Value.Value, normalizedName.Value.Value, StringComparison.Ordinal)))
            return new(AccountQueryStatus.Unavailable);
        return TargetResult(target, eventId);
    }

    public async Task<AccountQueryResult> SalaryTargetAsync(SessionPrincipal actor, string eventId, string number, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(number)) return new(AccountQueryStatus.InvalidInput);
        var authorization = await AuthorizeAsync(actor, eventId, cancellationToken);
        if (authorization?.Account?.Kind != AccountKind.Business) return new(AccountQueryStatus.Forbidden);
        var target = await store.GetAsync(number, cancellationToken);
        if (target is not null && (target.Number != number || !ValidAccount(target))) return new(AccountQueryStatus.Unavailable);
        return TargetResult(target, eventId);
    }

    public async Task<AccountQueryResult> SearchAsync(SessionPrincipal actor, string eventId, string? number = null, string? name = null,
        int pageSize = 20, string? cursor = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(eventId) || number is not null && string.IsNullOrWhiteSpace(number) ||
            cursor is not null && string.IsNullOrWhiteSpace(cursor) || pageSize is < 1 or > 100)
            return new(AccountQueryStatus.InvalidInput);
        var normalized = name is null ? null : IdentifierCalculator.NormalizeName(name);
        if (normalized is not null && !normalized.IsSuccess) return new(AccountQueryStatus.InvalidInput);
        var authorization = await AuthorizeAsync(actor, eventId, cancellationToken);
        if (authorization is null || !authorization.IsAdmin && !authorization.IsBank) return new(AccountQueryStatus.Forbidden);
        return await store.SearchAsync(new AccountSearch(actor.ActorId, eventId, number, normalized?.Value.Value, pageSize, cursor), cancellationToken);
    }

    private async Task<Authorization?> AuthorizeAsync(SessionPrincipal actor, string eventId, CancellationToken cancellationToken)
    {
        if (actor.Kind == SessionPrincipalKind.Admin && actor.ActorId == "admin" && actor.EventId is null && actor.Number is null)
            return new Authorization(true, false, null);
        if (actor.EventId != eventId || string.IsNullOrWhiteSpace(actor.Number) ||
            actor.Kind is not (SessionPrincipalKind.Person or SessionPrincipalKind.Business)) return null;
        var account = await store.GetAsync(actor.Number, cancellationToken);
        if (account is null || account.EventId != eventId || account.Number != actor.Number ||
            account.Kind is not (AccountKind.Person or AccountKind.Business) ||
            (account.Kind == AccountKind.Person ? SessionPrincipalKind.Person : SessionPrincipalKind.Business) != actor.Kind)
            return null;
        return new Authorization(false, account.Kind == AccountKind.Person && account.BankRole, account);
    }

    private static AccountQueryResult TargetResult(AccountDetails? target, string eventId) =>
        target is not null && target.EventId == eventId && target.Kind == AccountKind.Person
            ? new(AccountQueryStatus.Success, Target: new AccountSummary(target.Number, target.Name))
            : new(AccountQueryStatus.NotFound);

    private static bool ValidAccount(AccountDetails account) =>
        !string.IsNullOrWhiteSpace(account.EventId) && !string.IsNullOrWhiteSpace(account.Number) &&
        IdentifierCalculator.NormalizeName(account.Name).IsSuccess && account.Balance >= BigInteger.Zero &&
        account.Kind is AccountKind.Person or AccountKind.Business &&
        (account.Kind != AccountKind.Business || !account.BankRole);

    private sealed record Authorization(bool IsAdmin, bool IsBank, AccountDetails? Account);
}
