using ChanPay.Domain;

namespace ChanPay.Application.Tests;

[TestClass]
public sealed class BankRoleServiceTests
{
    private static readonly SessionPrincipal Admin = new(SessionPrincipalKind.Admin, "admin", null, null, false);
    private static readonly SessionPrincipal Bank = new(SessionPrincipalKind.Person, "event:101", "event", "101", true);

    [TestMethod]
    public async Task Admin_can_grant_and_employee_can_revoke_own_role()
    {
        var store = new Store();
        var service = new BankRoleService(store);
        var grant = await service.SetAsync(Admin, Guid.NewGuid(), "event", "101", true);
        var revoke = await service.SetAsync(Bank, Guid.NewGuid(), "event", "101", false);
        var denied = await service.SetAsync(Bank, Guid.NewGuid(), "event", "102", true);
        Assert.AreEqual(BankRoleOutcome.Updated, grant.Outcome);
        Assert.AreEqual(BankRoleOutcome.Updated, revoke.Outcome);
        Assert.AreEqual(BankRoleError.Forbidden, denied.Error);
        Assert.IsFalse(store.Get("101").Enabled);
    }

    [TestMethod]
    public async Task Rejects_business_and_cross_event_accounts_without_modifying_them()
    {
        var store = new Store();
        var service = new BankRoleService(store);
        var business = await service.SetAsync(Admin, Guid.NewGuid(), "event", "103", true);
        var foreign = await service.SetAsync(Admin, Guid.NewGuid(), "event", "104", true);
        Assert.AreEqual(BankRoleError.WrongAccountKind, business.Error);
        Assert.AreEqual(BankRoleError.AccountNotFound, foreign.Error);
        Assert.IsFalse(store.Get("103").Enabled);
        Assert.IsFalse(store.Get("104").Enabled);
    }

    [TestMethod]
    public async Task Lost_response_replays_same_operation_and_changed_request_conflicts()
    {
        var store = new Store { LoseNextResponse = true };
        var service = new BankRoleService(store);
        var key = Guid.NewGuid();
        var unknown = await service.SetAsync(Admin, key, "event", "101", true);
        var replay = await service.SetAsync(Admin, key, "event", "101", true);
        var conflict = await service.SetAsync(Admin, key, "event", "101", false);
        Assert.AreEqual(BankRoleOutcome.OutcomeUnknown, unknown.Outcome);
        Assert.AreEqual(BankRoleOutcome.Updated, replay.Outcome);
        Assert.IsTrue(replay.Replayed);
        Assert.AreEqual(BankRoleError.IdempotencyConflict, conflict.Error);
    }

    [TestMethod]
    public async Task Revocation_between_read_and_commit_prevents_employee_update()
    {
        var store = new Store();
        var service = new BankRoleService(store);
        await service.SetAsync(Admin, Guid.NewGuid(), "event", "101", true);
        store.Pause();
        var pending = service.SetAsync(Bank, Guid.NewGuid(), "event", "102", true);
        await store.Arrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.SetAsync(Admin, Guid.NewGuid(), "event", "101", false);
        store.Release();
        var result = await pending;
        Assert.AreEqual(BankRoleError.Forbidden, result.Error);
        Assert.IsFalse(store.Get("102").Enabled);
    }

    private sealed class Store : IBankRoleStore
    {
        private readonly object sync = new();
        private readonly Dictionary<string, BankRoleAccount> accounts = new()
        {
            ["101"] = new("event", "101", AccountKind.Person, false, "1"),
            ["102"] = new("event", "102", AccountKind.Person, false, "1"),
            ["103"] = new("event", "103", AccountKind.Business, false, "1"),
            ["104"] = new("other", "104", AccountKind.Person, false, "1")
        };
        private readonly Dictionary<(string, Guid), BankRoleDecision> operations = new();
        private TaskCompletionSource? gate;
        private bool pauseNext;
        public TaskCompletionSource? Arrived { get; private set; }
        public bool LoseNextResponse { get; set; }
        public BankRoleAccount Get(string number) { lock (sync) return accounts[number]; }
        public void Pause() { gate = new(TaskCreationOptions.RunContinuationsAsynchronously); Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously); pauseNext = true; }
        public void Release() => gate!.SetResult();

        public Task<BankRoleSnapshot?> ReadAsync(BankRoleRead request, CancellationToken cancellationToken)
        {
            lock (sync)
            {
                var actor = request.ActorNumber is null ? null : accounts.GetValueOrDefault(request.ActorNumber);
                return Task.FromResult<BankRoleSnapshot?>(new(actor, accounts.GetValueOrDefault(request.TargetNumber), operations.GetValueOrDefault((request.ActorId, request.OperationKey))));
            }
        }

        public async Task<BankRoleCommit> CommitAsync(BankRoleWrite request, CancellationToken cancellationToken)
        {
            Task? wait = null;
            lock (sync)
            {
                if (pauseNext) { pauseNext = false; wait = gate!.Task; Arrived!.SetResult(); }
            }
            if (wait is not null) await wait.WaitAsync(cancellationToken);
            lock (sync)
            {
                if ((request.Read.ActorNumber is not null && accounts.GetValueOrDefault(request.Read.ActorNumber) != request.Actor) ||
                    accounts.GetValueOrDefault(request.Read.TargetNumber) != request.Target)
                    return new(BankRoleCommitStatus.ConditionFailed, null);
                var key = (request.Read.ActorId, request.Read.OperationKey);
                if (operations.TryGetValue(key, out var existing)) return new(BankRoleCommitStatus.Committed, existing);
                var decision = new BankRoleDecision(request.RequestHash, request.Enabled, request.Rejection);
                if (request.Enabled is not null)
                {
                    var target = request.Target!;
                    accounts[target.Number] = target with { Enabled = request.Enabled.Value, Version = Guid.NewGuid().ToString("N") };
                }
                operations.Add(key, decision);
                if (!LoseNextResponse) return new(BankRoleCommitStatus.Committed, decision);
                LoseNextResponse = false;
                return new(BankRoleCommitStatus.OutcomeUnknown, null);
            }
        }
    }
}
