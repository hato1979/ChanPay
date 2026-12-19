using System.Reflection;
using System.Text.Json;
using ChanPay.Api;
using ChanPay.Application;
using ChanPay.Cards;
using ChanPay.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ChanPay.Api.Tests;

[TestClass]
public sealed class ApiAuthenticationTests
{
    [TestMethod]
    public async Task AccountReadWithoutBearerTokenReturnsUnauthorizedWithoutAccessingStores()
    {
        var api = CreateApi();
        var context = new DefaultHttpContext();

        var result = await api.GetAccount(context.Request, "event-1", "101", CancellationToken.None);

        var response = result as ObjectResult;
        Assert.IsNotNull(response);
        Assert.AreEqual(StatusCodes.Status401Unauthorized, response.StatusCode);
        var json = JsonSerializer.SerializeToElement(response.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.AreEqual("NOT_AUTHENTICATED", json.GetProperty("error").GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task InvalidPageSizeIsRejectedInsteadOfUsingTheDefault()
    {
        const string token = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var api = CreateApi(new AdminSessionStore());
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {token}";
        context.Request.QueryString = new QueryString("?pageSize=invalid");

        var result = await api.ListEvents(context.Request, CancellationToken.None);

        var response = result as ObjectResult;
        Assert.IsNotNull(response);
        Assert.AreEqual(StatusCodes.Status400BadRequest, response.StatusCode);
    }

    [TestMethod]
    [DataRow("admin", "event-1", "101", true)]
    [DataRow("admin", "event-2", "102", true)]
    [DataRow("bank", "event-1", "101", true)]
    [DataRow("bank", "event-2", "102", false)]
    [DataRow("person", "event-1", "105", false)]
    [DataRow("business", "event-1", "106", false)]
    [DataRow("admin", "event-1", "103", false)]
    [DataRow("bank", "event-1", "103", false)]
    public async Task CardPdfEnforcesBankAndEventBoundaries(string role, string eventId, string number, bool allowed)
    {
        ISessionStore sessions = role switch
        {
            "admin" => new AdminSessionStore(),
            "bank" => new AccountSessionStore(new SessionAccount("event-1", "104", AccountKind.Person, true)),
            "person" => new AccountSessionStore(new SessionAccount("event-1", "105", AccountKind.Person, false)),
            "business" => new AccountSessionStore(new SessionAccount("event-1", "106", AccountKind.Business, false)),
            _ => throw new AssertFailedException("Unexpected role.")
        };
        var api = CreateApi(sessions, new CardAccountStore(), new CardEventStore());
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {new string('A', 43)}";

        var result = await api.GetAccountCard(context.Request, eventId, number, CancellationToken.None);

        if (allowed)
        {
            var pdf = result as FileContentResult;
            Assert.IsNotNull(pdf);
            Assert.AreEqual("application/pdf", pdf.ContentType);
            Assert.IsTrue(pdf.FileContents.AsSpan().StartsWith("%PDF-"u8));
            Assert.AreEqual("inline; filename=chanpay-card.pdf", context.Response.Headers.ContentDisposition.ToString());
        }
        else
        {
            var forbidden = result as ObjectResult;
            Assert.IsNotNull(forbidden);
            Assert.AreEqual(StatusCodes.Status403Forbidden, forbidden.StatusCode);
        }
    }

    private static ApiFunctions CreateApi(ISessionStore? sessionStore = null,
        IAccountQueryStore? accountStore = null, IEventQueryStore? eventStore = null) => new(
        new SessionService(sessionStore ?? UnusedStore<ISessionStore>(), TimeProvider.System),
        new EventCreationService(UnusedStore<IEventCreationStore>()),
        new EventQueryService(eventStore ?? UnusedStore<IEventQueryStore>()),
        new AccountOpeningService(UnusedStore<IAccountOpeningStore>()),
        new AccountQueryService(accountStore ?? UnusedStore<IAccountQueryStore>()),
        new BankRoleService(UnusedStore<IBankRoleStore>()),
        new TransactionApplicationService(UnusedStore<ITransactionApplicationStore>()),
        new HistoryQueryService(UnusedStore<IHistoryQueryStore>()),
        new OperationQueryService(UnusedStore<IOperationQueryStore>()),
        new PersonalAccountCardPdfGenerator());

    private static T UnusedStore<T>() where T : class => DispatchProxy.Create<T, UnusedStoreProxy>();

    private class UnusedStoreProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new AssertFailedException($"Unexpected store access: {targetMethod?.Name}");
    }

    private sealed class AdminSessionStore : ISessionStore
    {
        public Task<SessionAccount?> FindAccountAsync(string normalizedEventCode, string normalizedName, CancellationToken cancellationToken) => Task.FromResult<SessionAccount?>(null);
        public Task<SessionAccount?> GetAccountAsync(string number, CancellationToken cancellationToken) => Task.FromResult<SessionAccount?>(null);
        public Task<bool> TryCreateAsync(string tokenHash, StoredSession session, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<StoredSession?> GetAsync(string tokenHash, CancellationToken cancellationToken) =>
            Task.FromResult<StoredSession?>(new StoredSession(SessionPrincipalKind.Admin, null, null, DateTimeOffset.UtcNow.AddHours(1)));
        public Task DeleteAsync(string tokenHash, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class AccountSessionStore(SessionAccount account) : ISessionStore
    {
        public Task<SessionAccount?> FindAccountAsync(string normalizedEventCode, string normalizedName, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<SessionAccount?> GetAccountAsync(string number, CancellationToken cancellationToken) =>
            Task.FromResult<SessionAccount?>(number == account.Number ? account : null);
        public Task<bool> TryCreateAsync(string tokenHash, StoredSession session, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<StoredSession?> GetAsync(string tokenHash, CancellationToken cancellationToken) =>
            Task.FromResult<StoredSession?>(new StoredSession(account.Kind == AccountKind.Person ? SessionPrincipalKind.Person : SessionPrincipalKind.Business,
                account.EventId, account.Number, DateTimeOffset.UtcNow.AddHours(1)));
        public Task DeleteAsync(string tokenHash, CancellationToken cancellationToken) => throw new NotImplementedException();
    }

    private sealed class CardAccountStore : IAccountQueryStore
    {
        private static readonly Dictionary<string, AccountDetails> Accounts = new()
        {
            ["101"] = new("event-1", "101", AccountKind.Person, "Alice", 3000, false),
            ["102"] = new("event-2", "102", AccountKind.Person, "Bob", 3000, false),
            ["103"] = new("event-1", "103", AccountKind.Business, "Shop", 0, false),
            ["104"] = new("event-1", "104", AccountKind.Person, "Bank", 3000, true),
            ["105"] = new("event-1", "105", AccountKind.Person, "Person", 3000, false),
            ["106"] = new("event-1", "106", AccountKind.Business, "Store", 0, false)
        };

        public Task<AccountDetails?> GetAsync(string number, CancellationToken cancellationToken) =>
            Task.FromResult(Accounts.GetValueOrDefault(number));
        public Task<string?> FindEventIdAsync(string normalizedCode, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<AccountDetails?> FindByNameAsync(string eventId, string normalizedName, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<AccountQueryResult> SearchAsync(AccountSearch search, CancellationToken cancellationToken) => throw new NotImplementedException();
    }

    private sealed class CardEventStore : IEventQueryStore
    {
        public Task<EventQueryResult> GetPageAsync(string actorId, int pageSize, string? cursor, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<CreatedEvent?> GetByIdAsync(string eventId, CancellationToken cancellationToken) =>
            Task.FromResult<CreatedEvent?>(new CreatedEvent(eventId, "Event"));
    }
}
