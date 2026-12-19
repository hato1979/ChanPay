using System.Numerics;
using ChanPay.Domain;

namespace ChanPay.Application.Tests;

[TestClass]
public sealed class HistoryQueryServiceTests
{
    private static readonly SessionPrincipal Person = new(SessionPrincipalKind.Person, "event:101", "event", "101", true);
    private static readonly SessionPrincipal Shop = new(SessionPrincipalKind.Business, "event:102", "event", "102", false);
    private static readonly SessionPrincipal Admin = new(SessionPrincipalKind.Admin, "admin", null, null, false);

    [TestMethod]
    public async Task Owner_can_query_own_history_but_not_other_accounts()
    {
        var store = new Store();
        var service = new HistoryQueryService(store);
        var own = await service.GetAsync(Shop, "event", "102");
        var other = await service.GetAsync(Shop, "event", "101");
        Assert.AreEqual(HistoryQueryStatus.Success, own.Status);
        Assert.AreEqual("102", store.LastQuery!.AccountNumber);
        Assert.AreEqual(HistoryQueryStatus.Forbidden, other.Status);
    }

    [TestMethod]
    public async Task Bank_access_uses_current_role_and_never_crosses_event()
    {
        var store = new Store();
        var service = new HistoryQueryService(store);
        var bank = await service.GetAsync(Person, "event", null);
        store.Accounts["101"] = store.Accounts["101"] with { BankRole = false };
        var revoked = await service.GetAsync(Person, "event", "102");
        var crossEvent = await service.GetAsync(Person, "other", null);
        var own = await service.GetAsync(Person, "event", "101");
        Assert.AreEqual(HistoryQueryStatus.Success, bank.Status);
        Assert.AreEqual(HistoryQueryStatus.Forbidden, revoked.Status);
        Assert.AreEqual(HistoryQueryStatus.Forbidden, crossEvent.Status);
        Assert.AreEqual(HistoryQueryStatus.Success, own.Status);
    }

    [TestMethod]
    public async Task Admin_target_is_checked_and_cursor_is_bound_to_query()
    {
        var store = new Store();
        var service = new HistoryQueryService(store);
        var first = await service.GetAsync(Admin, "event", "101");
        var next = await service.GetAsync(Admin, "event", "101", cursor: first.Page!.NextCursor);
        var changed = await service.GetAsync(Admin, "event", "102", cursor: first.Page.NextCursor);
        var foreign = await service.GetAsync(Admin, "event", "201");
        Assert.AreEqual(HistoryQueryStatus.Success, next.Status);
        Assert.AreEqual(HistoryQueryStatus.InvalidCursor, changed.Status);
        Assert.AreEqual(HistoryQueryStatus.NotFound, foreign.Status);
        Assert.AreEqual(BigInteger.Zero, first.Page.Items[0].Amount);
    }

    private sealed class Store : IHistoryQueryStore
    {
        public Dictionary<string, SessionAccount> Accounts { get; } = new()
        {
            ["101"] = new("event", "101", AccountKind.Person, true),
            ["102"] = new("event", "102", AccountKind.Business, false),
            ["201"] = new("other", "201", AccountKind.Person, false)
        };
        public HistoryQuery? LastQuery { get; private set; }
        private HistoryQuery? cursorQuery;
        public Task<SessionAccount?> GetAccountAsync(string number, CancellationToken cancellationToken) => Task.FromResult(Accounts.GetValueOrDefault(number));
        public Task<HistoryQueryResult> QueryAsync(HistoryQuery query, CancellationToken cancellationToken)
        {
            LastQuery = query;
            if (query.Cursor is not null && (query.Cursor != "opaque" || cursorQuery is null || query.ActorId != cursorQuery.ActorId ||
                query.EventId != cursorQuery.EventId || query.AccountNumber != cursorQuery.AccountNumber))
                return Task.FromResult(new HistoryQueryResult(HistoryQueryStatus.InvalidCursor));
            if (query.EventId is not ("event" or "other"))
                return Task.FromResult(new HistoryQueryResult(HistoryQueryStatus.NotFound));
            cursorQuery = query;
            var item = new HistoryItem("opening", TransactionKind.Opening, DateTimeOffset.UnixEpoch, BigInteger.Zero, null, null, false, null);
            return Task.FromResult(new HistoryQueryResult(HistoryQueryStatus.Success, new HistoryPage([item], "opaque")));
        }
    }
}
