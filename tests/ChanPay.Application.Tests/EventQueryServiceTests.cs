namespace ChanPay.Application.Tests;

[TestClass]
public sealed class EventQueryServiceTests
{
    [TestMethod]
    public async Task Admin_can_list_and_other_principals_are_forbidden()
    {
        var store = new Store();
        var service = new EventQueryService(store);
        var admin = new SessionPrincipal(SessionPrincipalKind.Admin, "admin", null, null, false);
        var banker = new SessionPrincipal(SessionPrincipalKind.Person, "event:101", "event", "101", true);
        var result = await service.GetPageAsync(admin, 10, "cursor");
        var denied = await service.GetPageAsync(banker);
        Assert.AreEqual(EventQueryStatus.Success, result.Status);
        Assert.AreEqual("festival", result.Page!.Items.Single().Code);
        Assert.AreEqual(10, store.PageSize);
        Assert.AreEqual("cursor", store.Cursor);
        Assert.AreEqual(EventQueryStatus.Forbidden, denied.Status);
        Assert.AreEqual(1, store.Calls);
    }

    [TestMethod]
    public async Task Invalid_page_size_does_not_query_store()
    {
        var store = new Store();
        var service = new EventQueryService(store);
        var admin = new SessionPrincipal(SessionPrincipalKind.Admin, "admin", null, null, false);
        Assert.AreEqual(EventQueryStatus.InvalidInput, (await service.GetPageAsync(admin, 0)).Status);
        Assert.AreEqual(EventQueryStatus.InvalidInput, (await service.GetPageAsync(admin, 101)).Status);
        Assert.AreEqual(0, store.Calls);
    }

    [TestMethod]
    public async Task Bank_employee_can_read_only_their_own_event_code()
    {
        var store = new Store();
        var service = new EventQueryService(store);
        var banker = new SessionPrincipal(SessionPrincipalKind.Person, "event:101", "event", "101", true);

        var allowed = await service.GetByIdAsync(banker, "event");
        var denied = await service.GetByIdAsync(banker, "other-event");

        Assert.AreEqual(EventQueryStatus.Success, allowed.Status);
        Assert.AreEqual("festival", allowed.Event!.Code);
        Assert.AreEqual(EventQueryStatus.Forbidden, denied.Status);
        Assert.AreEqual(1, store.ByIdCalls);
    }

    private sealed class Store : IEventQueryStore
    {
        public int Calls { get; private set; }
        public int ByIdCalls { get; private set; }
        public int PageSize { get; private set; }
        public string? Cursor { get; private set; }
        public Task<EventQueryResult> GetPageAsync(string actorId, int pageSize, string? cursor, CancellationToken cancellationToken)
        {
            Calls++;
            PageSize = pageSize;
            Cursor = cursor;
            return Task.FromResult(new EventQueryResult(EventQueryStatus.Success, new EventPage([new CreatedEvent("event", "festival")], null)));
        }

        public Task<CreatedEvent?> GetByIdAsync(string eventId, CancellationToken cancellationToken)
        {
            ByIdCalls++;
            return Task.FromResult<CreatedEvent?>(new CreatedEvent(eventId, "festival"));
        }
    }
}
