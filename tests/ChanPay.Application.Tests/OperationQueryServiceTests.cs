using System.Text.Json;
using ChanPay.Domain;

namespace ChanPay.Application.Tests;

[TestClass]
public sealed class OperationQueryServiceTests
{
    private static readonly SessionPrincipal Bank = new(SessionPrincipalKind.Person, "event:101", "event", "101", true);

    [TestMethod]
    public async Task Settled_result_can_be_read_until_bank_role_is_revoked()
    {
        var store = new Store();
        var service = new OperationQueryService(store);
        var result = await service.GetAsync(Bank, store.Key);
        Assert.AreEqual(OperationQueryStatus.Found, result.Status);
        Assert.AreEqual(OperationState.Succeeded, result.Operation!.State);
        store.Account = store.Account with { BankRole = false };
        Assert.AreEqual(OperationQueryStatus.Forbidden, (await service.GetAsync(Bank, store.Key)).Status);
    }

    [TestMethod]
    public async Task Unknown_key_is_not_a_definite_failed_operation()
    {
        var store = new Store();
        var result = await new OperationQueryService(store).GetAsync(Bank, Guid.NewGuid());
        Assert.AreEqual(OperationQueryStatus.NotFound, result.Status);
        Assert.IsNull(result.Operation);
    }

    [TestMethod]
    public async Task Foreign_or_malformed_operation_result_is_never_returned()
    {
        var store = new Store();
        var service = new OperationQueryService(store);
        store.Operation = store.Operation with { EventId = "other" };
        Assert.AreEqual(OperationQueryStatus.Forbidden, (await service.GetAsync(Bank, store.Key)).Status);
        store.Operation = store.Operation with { EventId = "event", ActorId = "other" };
        Assert.AreEqual(OperationQueryStatus.Unavailable, (await service.GetAsync(Bank, store.Key)).Status);
        store.Operation = store.Operation with { ActorId = Bank.ActorId, HttpStatus = 0 };
        Assert.AreEqual(OperationQueryStatus.Unavailable, (await service.GetAsync(Bank, store.Key)).Status);
        store.Operation = store.Operation with { HttpStatus = 202 };
        Assert.AreEqual(OperationQueryStatus.Unavailable, (await service.GetAsync(Bank, store.Key)).Status);
        store.Operation = store.Operation with { HttpStatus = 201, Result = JsonSerializer.SerializeToElement<object?>(null) };
        Assert.AreEqual(OperationQueryStatus.Unavailable, (await service.GetAsync(Bank, store.Key)).Status);
    }

    private sealed class Store : IOperationQueryStore
    {
        public Guid Key { get; } = Guid.NewGuid();
        public SessionAccount Account { get; set; } = new("event", "101", AccountKind.Person, true);
        public SettledOperation Operation { get; set; } = new("event:101", "event", OperationAccess.Bank, OperationState.Succeeded, 201, JsonSerializer.SerializeToElement(new { number = "102" }));
        public Task<SettledOperation?> FindAsync(string actorId, Guid operationKey, CancellationToken cancellationToken) => Task.FromResult(operationKey == Key ? Operation : null);
        public Task<SessionAccount?> GetAccountAsync(string number, CancellationToken cancellationToken) => Task.FromResult<SessionAccount?>(number == Account.Number ? Account : null);
    }
}
