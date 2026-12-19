using System.Security.Cryptography;
using System.Text;
using ChanPay.Domain;

namespace ChanPay.Application;

public enum SessionPrincipalKind { Admin, Person, Business }

public sealed record SessionPrincipal(
    SessionPrincipalKind Kind, string ActorId, string? EventId, string? Number, bool BankRole);

public sealed record SessionAccount(string EventId, string Number, AccountKind Kind, bool BankRole);

public sealed record StoredSession(SessionPrincipalKind Kind, string? EventId, string? Number, DateTimeOffset ExpiresAt);

public sealed record CreatedSession(string Token, DateTimeOffset ExpiresAt, SessionPrincipal Principal);

/// <summary>Persists hashed sessions and resolves account identities against current data.</summary>
public interface ISessionStore
{
    /// <summary>Finds an account by the normalized event code and normalized account name.</summary>
    Task<SessionAccount?> FindAccountAsync(string normalizedEventCode, string normalizedName, CancellationToken cancellationToken);

    /// <summary>Reads the current account by its globally unique number.</summary>
    Task<SessionAccount?> GetAccountAsync(string number, CancellationToken cancellationToken);

    /// <summary>Atomically creates a session only if its token hash is absent.</summary>
    Task<bool> TryCreateAsync(string tokenHash, StoredSession session, CancellationToken cancellationToken);

    Task<StoredSession?> GetAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>Invalidates the session even if background TTL cleanup has not run.</summary>
    Task DeleteAsync(string tokenHash, CancellationToken cancellationToken);
}

/// <summary>Issues and resolves toy-app sessions; names and event codes are not secure authentication.</summary>
public sealed class SessionService(ISessionStore store, TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);
    private const int TokenLength = 43;

    public async Task<CreatedSession?> LoginAdminAsync(string? name, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(name, "admin", StringComparison.Ordinal)) return null;
        return await CreateAsync(new StoredSession(SessionPrincipalKind.Admin, null, null, clock.GetUtcNow() + Lifetime),
            new SessionPrincipal(SessionPrincipalKind.Admin, "admin", null, null, false), cancellationToken);
    }

    public async Task<CreatedSession?> LoginAccountAsync(string? eventCode, string? name, CancellationToken cancellationToken = default)
    {
        var normalizedEvent = IdentifierCalculator.NormalizeEventCode(eventCode);
        var normalizedName = IdentifierCalculator.NormalizeName(name);
        if (!normalizedEvent.IsSuccess || !normalizedName.IsSuccess) return null;

        var account = await store.FindAccountAsync(normalizedEvent.Value.Value, normalizedName.Value.Value, cancellationToken);
        if (account is null) return null;
        var principal = PrincipalFor(account);
        var session = new StoredSession(principal.Kind, account.EventId, account.Number, clock.GetUtcNow() + Lifetime);
        return await CreateAsync(session, principal, cancellationToken);
    }

    public async Task<SessionPrincipal?> ResolveAsync(string? token, CancellationToken cancellationToken = default)
    {
        if (!IsValidToken(token)) return null;
        var session = await store.GetAsync(HashToken(token!), cancellationToken);
        if (session is null || session.ExpiresAt <= clock.GetUtcNow()) return null;
        if (session.Kind == SessionPrincipalKind.Admin)
        {
            if (session.EventId is not null || session.Number is not null)
                throw new InvalidOperationException("Invalid admin session in store.");
            return new SessionPrincipal(SessionPrincipalKind.Admin, "admin", null, null, false);
        }

        if (string.IsNullOrEmpty(session.EventId) || string.IsNullOrEmpty(session.Number))
            throw new InvalidOperationException("Invalid account session in store.");
        var account = await store.GetAccountAsync(session.Number, cancellationToken);
        if (account is null || account.EventId != session.EventId || account.Number != session.Number) return null;
        var principal = PrincipalFor(account);
        return principal.Kind == session.Kind ? principal : null;
    }

    public async Task LogoutAsync(string? token, CancellationToken cancellationToken = default)
    {
        if (IsValidToken(token)) await store.DeleteAsync(HashToken(token!), cancellationToken);
    }

    private async Task<CreatedSession> CreateAsync(StoredSession session, SessionPrincipal principal, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (await store.TryCreateAsync(HashToken(token), session, cancellationToken))
                return new CreatedSession(token, session.ExpiresAt, principal);
        }
        throw new InvalidOperationException("Unable to create a unique session.");
    }

    private static SessionPrincipal PrincipalFor(SessionAccount account)
    {
        if (string.IsNullOrWhiteSpace(account.EventId) || string.IsNullOrWhiteSpace(account.Number))
            throw new InvalidOperationException("Invalid account identity in store.");
        var kind = account.Kind switch
        {
            AccountKind.Person => SessionPrincipalKind.Person,
            AccountKind.Business when !account.BankRole => SessionPrincipalKind.Business,
            _ => throw new InvalidOperationException("Invalid account kind or bank role in store.")
        };
        return new SessionPrincipal(kind, $"{account.EventId}:{account.Number}", account.EventId, account.Number, account.BankRole);
    }

    private static bool IsValidToken(string? token) => token is { Length: TokenLength } &&
        token.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    private static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
}
