using ChanPay.Domain;

namespace ChanPay.Application.Tests;

[TestClass]
public sealed class SessionServiceTests
{
    [TestMethod]
    public async Task Admin_requires_exact_name_and_session_can_be_logged_out()
    {
        var store = new SessionTestStore();
        var service = new SessionService(store, new TestClock());
        Assert.IsNull(await service.LoginAdminAsync("Admin"));
        var login = await service.LoginAdminAsync("admin");
        Assert.IsNotNull(login);
        Assert.AreEqual(SessionPrincipalKind.Admin, (await service.ResolveAsync(login.Token))!.Kind);
        Assert.IsFalse(store.Sessions.ContainsKey(login.Token));
        await service.LogoutAsync(login.Token);
        Assert.IsNull(await service.ResolveAsync(login.Token));
    }

    [TestMethod]
    public async Task Account_login_normalizes_input_and_reloads_bank_role()
    {
        var store = new SessionTestStore();
        var service = new SessionService(store, new TestClock());
        var login = await service.LoginAccountAsync(" event ", " e\u0301 ");
        Assert.IsNotNull(login);
        Assert.AreEqual("event-id:101", login.Principal.ActorId);
        Assert.IsTrue(login.Principal.BankRole);
        store.Account = store.Account with { BankRole = false };
        var principal = await service.ResolveAsync(login.Token);
        Assert.IsNotNull(principal);
        Assert.IsFalse(principal.BankRole);
        Assert.AreEqual(SessionPrincipalKind.Person, principal.Kind);
        Assert.IsNull(await service.LoginAccountAsync("other", "é"));
    }

    [TestMethod]
    public async Task Expiration_is_enforced_without_store_ttl_cleanup()
    {
        var store = new SessionTestStore();
        var clock = new TestClock();
        var service = new SessionService(store, clock);
        var login = await service.LoginAdminAsync("admin");
        Assert.IsNotNull(login);
        clock.Now = login.ExpiresAt.AddTicks(-1);
        Assert.IsNotNull(await service.ResolveAsync(login.Token));
        clock.Now = login.ExpiresAt;
        Assert.IsNull(await service.ResolveAsync(login.Token));
        Assert.AreEqual(1, store.Sessions.Count);
    }

    [TestMethod]
    public async Task Changed_account_identity_does_not_inherit_session()
    {
        var store = new SessionTestStore();
        var service = new SessionService(store, new TestClock());
        var login = await service.LoginAccountAsync("event", "é");
        Assert.IsNotNull(login);
        store.Account = store.Account with { EventId = "other" };
        Assert.IsNull(await service.ResolveAsync(login.Token));
        store.Account = store.Account with { EventId = "event-id", Kind = AccountKind.Business, BankRole = false };
        Assert.IsNull(await service.ResolveAsync(login.Token));
    }

    [TestMethod]
    public async Task Invalid_token_never_resolves_and_unknown_identity_is_rejected()
    {
        var service = new SessionService(new SessionTestStore(), new TestClock());
        Assert.IsNull(await service.ResolveAsync("not-a-token"));
        Assert.IsNull(await service.LoginAccountAsync("event", "unknown"));
        Assert.IsNull(await service.LoginAccountAsync(null, "é"));
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class SessionTestStore : ISessionStore
    {
        public SessionAccount Account { get; set; } = new("event-id", "101", AccountKind.Person, true);
        public Dictionary<string, StoredSession> Sessions { get; } = new();

        public Task<SessionAccount?> FindAccountAsync(string normalizedEventCode, string normalizedName, CancellationToken cancellationToken) =>
            Task.FromResult<SessionAccount?>(normalizedEventCode == "event" && normalizedName == "é" ? Account : null);

        public Task<SessionAccount?> GetAccountAsync(string number, CancellationToken cancellationToken) =>
            Task.FromResult<SessionAccount?>(number == Account.Number ? Account : null);

        public Task<bool> TryCreateAsync(string tokenHash, StoredSession session, CancellationToken cancellationToken) =>
            Task.FromResult(Sessions.TryAdd(tokenHash, session));

        public Task<StoredSession?> GetAsync(string tokenHash, CancellationToken cancellationToken) =>
            Task.FromResult(Sessions.GetValueOrDefault(tokenHash));

        public Task DeleteAsync(string tokenHash, CancellationToken cancellationToken)
        {
            Sessions.Remove(tokenHash);
            return Task.CompletedTask;
        }
    }
}
