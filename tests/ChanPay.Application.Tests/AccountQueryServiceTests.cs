using ChanPay.Domain;

namespace ChanPay.Application.Tests;

[TestClass]
public sealed class AccountQueryServiceTests
{
    private static readonly SessionPrincipal Shop = new(SessionPrincipalKind.Business, "event:102", "event", "102", false);
    private static readonly SessionPrincipal Bank = new(SessionPrincipalKind.Person, "event:101", "event", "101", true);

    [TestMethod]
    public async Task Store_can_resolve_person_by_qr_and_salary_number_but_not_read_other_balances()
    {
        var store = new Store();
        var service = new AccountQueryService(store);
        var qr = await service.PaymentTargetAsync(Shop, "event", " shop-event ", " e\u0301 ");
        var salary = await service.SalaryTargetAsync(Shop, "event", "101");
        var otherDetails = await service.GetAsync(Shop, "event", "101");
        Assert.AreEqual(AccountQueryStatus.Success, qr.Status);
        Assert.AreEqual(new AccountSummary("101", "é"), qr.Target);
        Assert.AreEqual(qr.Target, salary.Target);
        Assert.AreEqual(AccountQueryStatus.Forbidden, otherDetails.Status);
    }

    [TestMethod]
    public async Task Payment_rejects_foreign_event_and_salary_rejects_business_or_foreign_account()
    {
        var service = new AccountQueryService(new Store());
        var foreignQr = await service.PaymentTargetAsync(Shop, "event", "foreign", "é");
        var business = await service.SalaryTargetAsync(Shop, "event", "102");
        var foreign = await service.SalaryTargetAsync(Shop, "event", "201");
        Assert.AreEqual(AccountQueryStatus.EventMismatch, foreignQr.Status);
        Assert.AreEqual(AccountQueryStatus.NotFound, business.Status);
        Assert.AreEqual(AccountQueryStatus.NotFound, foreign.Status);
    }

    [TestMethod]
    public async Task Search_uses_current_bank_role_and_passes_normalized_conditions()
    {
        var store = new Store();
        var service = new AccountQueryService(store);
        var search = await service.SearchAsync(Bank, "event", name: " e\u0301 ");
        Assert.AreEqual(AccountQueryStatus.Success, search.Status);
        Assert.AreEqual("é", store.LastSearch!.NormalizedName);
        store.Accounts["101"] = store.Accounts["101"] with { BankRole = false };
        Assert.AreEqual(AccountQueryStatus.Forbidden, (await service.SearchAsync(Bank, "event")).Status);
        Assert.AreEqual(AccountQueryStatus.Success, (await service.GetAsync(Bank, "event", "101")).Status);
        Assert.AreEqual(AccountQueryStatus.Forbidden, (await service.GetAsync(Bank, "event", "102")).Status);
    }

    [TestMethod]
    public async Task Bank_is_denied_access_outside_own_event_even_if_target_exists()
    {
        var service = new AccountQueryService(new Store());
        Assert.AreEqual(AccountQueryStatus.Forbidden, (await service.GetAsync(Bank, "other", "201")).Status);
        Assert.AreEqual(AccountQueryStatus.Forbidden, (await service.SearchAsync(Bank, "other")).Status);
        Assert.AreEqual(AccountQueryStatus.Forbidden, (await service.PaymentTargetAsync(Bank, "event", "shop-event", "é")).Status);
    }

    [TestMethod]
    public async Task Mismatched_or_invalid_store_account_is_not_returned_as_a_payment_target()
    {
        var store = new Store();
        var service = new AccountQueryService(store);
        store.Accounts["101"] = store.Accounts["101"] with { Number = "999" };
        Assert.AreEqual(AccountQueryStatus.Unavailable, (await service.SalaryTargetAsync(Shop, "event", "101")).Status);
        store.Accounts["101"] = store.Accounts["101"] with { Number = "101", Balance = -1 };
        Assert.AreEqual(AccountQueryStatus.Unavailable, (await service.PaymentTargetAsync(Shop, "event", "shop-event", "é")).Status);
    }

    private sealed class Store : IAccountQueryStore
    {
        public Dictionary<string, AccountDetails> Accounts { get; } = new()
        {
            ["101"] = new("event", "101", AccountKind.Person, "é", 3000, true),
            ["102"] = new("event", "102", AccountKind.Business, "Shop", 0, false),
            ["201"] = new("other", "201", AccountKind.Person, "Other", 3000, false)
        };
        public AccountSearch? LastSearch { get; private set; }
        public Task<AccountDetails?> GetAsync(string number, CancellationToken cancellationToken) => Task.FromResult(Accounts.GetValueOrDefault(number));
        public Task<string?> FindEventIdAsync(string normalizedCode, CancellationToken cancellationToken) =>
            Task.FromResult(normalizedCode switch { "shop-event" => "event", "foreign" => "other", _ => null });
        public Task<AccountDetails?> FindByNameAsync(string eventId, string normalizedName, CancellationToken cancellationToken) =>
            Task.FromResult(Accounts.Values.SingleOrDefault(account => account.EventId == eventId && account.Name == normalizedName));
        public Task<AccountQueryResult> SearchAsync(AccountSearch search, CancellationToken cancellationToken)
        {
            LastSearch = search;
            return Task.FromResult(new AccountQueryResult(AccountQueryStatus.Success, Page: new AccountPage([], null)));
        }
    }
}
