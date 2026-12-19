using System.Numerics;
using ChanPay.Domain;

namespace ChanPay.Application.Tests;

[TestClass]
public sealed class AccountOpeningServiceTests
{
    private static readonly AccountOpeningActor.Admin Admin = new("admin");

    [TestMethod]
    public async Task Concurrent_openings_allocate_unique_global_numbers_and_initial_history()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.PauseCommits(20);
        var service = new AccountOpeningService(store);
        var opens = Enumerable.Range(0, 20).Select(index => service.OpenAsync(
            Command(
                index % 2 == 0 ? "event-1" : "event-2",
                index % 3 == 0 ? AccountKind.Business : AccountKind.Person,
                $"account-{index}"))).ToArray();

        await store.CommitsArrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.ReleaseCommits();
        var results = await Task.WhenAll(opens);

        Assert.IsTrue(results.All(result => result.Kind == AccountOpeningResultKind.Opened));
        CollectionAssert.AreEqual(
            Enumerable.Range(101, 20).Select(value => value.ToString()).ToArray(),
            results.Select(result => int.Parse(result.Account!.Number)).Order().Select(value => value.ToString()).ToArray());
        Assert.AreEqual(20, store.Mutations.Count);
        Assert.IsTrue(store.Mutations.All(item =>
            item.Account.Kind == AccountKind.Person ? item.Account.Balance == 3000 : item.Account.Balance == BigInteger.Zero));
        Assert.IsTrue(store.Mutations.All(item => item.OpeningHistory.Amount == item.Account.Balance));
        Assert.IsTrue(store.Mutations.All(item => item.OpeningHistory.Kind == TransactionKind.Opening));
    }

    [TestMethod]
    public async Task Same_name_opened_concurrently_across_account_kinds_has_one_winner()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.PauseCommits(12);
        var service = new AccountOpeningService(store);
        var opens = Enumerable.Range(0, 12).Select(index => service.OpenAsync(
            Command("event-1", index % 2 == 0 ? AccountKind.Person : AccountKind.Business, "Same Name"))).ToArray();

        await store.CommitsArrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.ReleaseCommits();
        var results = await Task.WhenAll(opens);

        Assert.AreEqual(1, results.Count(result => result.Kind == AccountOpeningResultKind.Opened));
        Assert.AreEqual(11, results.Count(result => result.Error == AccountOpeningErrorCode.DuplicateName));
        Assert.AreEqual(1, store.Mutations.Count);
        Assert.AreEqual(12, store.Decisions.Count);
        Assert.AreEqual(11, store.Decisions.Count(decision => decision.Kind == AccountOpeningStoredDecisionKind.Rejected));
    }

    [TestMethod]
    public async Task Same_name_in_different_events_is_allowed()
    {
        var store = new LockingAtomicAccountOpeningStore();
        var service = new AccountOpeningService(store);

        var results = await Task.WhenAll(
            service.OpenAsync(Command("event-1", AccountKind.Person, "Shared")),
            service.OpenAsync(Command("event-2", AccountKind.Business, "Shared")));

        Assert.IsTrue(results.All(result => result.Kind == AccountOpeningResultKind.Opened));
        Assert.AreEqual(2, store.Mutations.Count);
    }

    [TestMethod]
    public async Task Bank_employee_from_other_event_is_rejected()
    {
        var store = new LockingAtomicAccountOpeningStore();
        var service = new AccountOpeningService(store);
        var actor = new AccountOpeningActor.BankEmployee("bank-2", "event-1", "202");

        var result = await service.OpenAsync(Command("event-1", "Other", AccountKind.Person, actor));

        Assert.AreEqual(AccountOpeningResultKind.Rejected, result.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.Forbidden, result.Error);
        Assert.AreEqual(0, store.Mutations.Count);
    }

    [TestMethod]
    public async Task Concurrent_bank_role_revocation_invalidates_stale_authorization()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.PauseCommits(1);
        var service = new AccountOpeningService(store);
        var actor = new AccountOpeningActor.BankEmployee("bank-1", "event-1", "101");
        var opening = service.OpenAsync(Command("event-1", "Must not open", AccountKind.Person, actor));

        while (!store.CommitGate!.Task.IsCompleted && store.CommitsArrived is null)
        {
            await Task.Yield();
        }
        await store.CommitsArrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.RevokeBankRole("bank-1");
        store.ReleaseCommits();
        var result = await opening;

        Assert.AreEqual(AccountOpeningResultKind.Rejected, result.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.Forbidden, result.Error);
        Assert.AreEqual(0, store.Mutations.Count);
        Assert.AreEqual(0, store.Decisions.Count);
    }

    [TestMethod]
    public async Task Concurrent_replay_does_not_return_result_after_bank_role_revocation()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.PauseCommits(1);
        var service = new AccountOpeningService(store);
        var actor = new AccountOpeningActor.BankEmployee("bank-1", "event-1", "101");
        var command = Command("event-1", "Concurrent replay", AccountKind.Person, actor);
        var delayed = service.OpenAsync(command);
        await store.CommitsArrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var first = await service.OpenAsync(command);
        store.RevokeBankRole("bank-1");
        store.ReleaseCommits();
        var replay = await delayed;

        Assert.AreEqual(AccountOpeningResultKind.Opened, first.Kind);
        Assert.AreEqual(AccountOpeningResultKind.Rejected, replay.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.Forbidden, replay.Error);
        Assert.AreEqual(1, store.Mutations.Count);
    }

    [TestMethod]
    public async Task Previously_opened_result_is_not_replayed_after_bank_role_revocation()
    {
        var store = new LockingAtomicAccountOpeningStore();
        var service = new AccountOpeningService(store);
        var actor = new AccountOpeningActor.BankEmployee("bank-1", "event-1", "101");
        var command = Command("event-1", "Opened while authorized", AccountKind.Person, actor);
        var first = await service.OpenAsync(command);
        store.RevokeBankRole("bank-1");

        var replay = await service.OpenAsync(command);

        Assert.AreEqual(AccountOpeningResultKind.Opened, first.Kind);
        Assert.AreEqual(AccountOpeningResultKind.Rejected, replay.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.Forbidden, replay.Error);
        Assert.AreEqual(1, store.Decisions.Count);
    }

    [TestMethod]
    public async Task Outcome_resolution_does_not_reveal_result_after_bank_role_revocation()
    {
        var store = new LockingAtomicAccountOpeningStore();
        var service = new AccountOpeningService(store);
        var actor = new AccountOpeningActor.BankEmployee("bank-1", "event-1", "101");
        var command = Command("event-1", "Hidden after revoke", AccountKind.Person, actor);
        store.ReturnOutcomeUnknownAfterCommit(command.OperationKey, revokeActorAfterCommit: "bank-1");

        var result = await service.OpenAsync(command);

        Assert.AreEqual(AccountOpeningResultKind.Rejected, result.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.Forbidden, result.Error);
        Assert.AreEqual(1, store.Mutations.Count);
        Assert.AreEqual(1, store.Decisions.Count);
    }

    [TestMethod]
    public async Task Exhausted_global_counter_rejects_without_mutation()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.SetCounter(1000);
        var result = await new AccountOpeningService(store).OpenAsync(
            Command("event-2", AccountKind.Person, "Unavailable"));

        Assert.AreEqual(AccountOpeningResultKind.Rejected, result.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.AccountNumbersExhausted, result.Error);
        Assert.AreEqual(0, store.Mutations.Count);
    }

    [TestMethod]
    public async Task Same_operation_key_concurrent_requests_open_once_and_all_replay_same_result()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.PauseCommits(8);
        var service = new AccountOpeningService(store);
        var command = Command("event-1", AccountKind.Person, "Idempotent") with { OperationKey = Guid.NewGuid() };
        var opens = Enumerable.Range(0, 8).Select(_ => service.OpenAsync(command)).ToArray();

        await store.CommitsArrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.ReleaseCommits();
        var results = await Task.WhenAll(opens);

        Assert.IsTrue(results.All(result => result.Kind == AccountOpeningResultKind.Opened));
        Assert.AreEqual(1, results.DistinctBy(result => result.Account!.Number).Count());
        Assert.AreEqual(1, store.Mutations.Count);
    }

    [TestMethod]
    public async Task Same_key_read_failure_is_unknown_while_other_request_succeeds()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.PauseNextReadAndThenFail();
        var service = new AccountOpeningService(store);
        var command = Command("event-1", AccountKind.Person, "Concurrent unknown");
        var uncertain = service.OpenAsync(command);
        await store.ReadArrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var settled = await service.OpenAsync(command);
        store.ReleaseRead();
        var unknown = await uncertain;

        Assert.AreEqual(AccountOpeningResultKind.Opened, settled.Kind);
        Assert.AreEqual(AccountOpeningResultKind.OutcomeUnknown, unknown.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.ReadUnavailable, unknown.Error);
        Assert.AreEqual(1, store.Mutations.Count);
    }

    [TestMethod]
    public async Task Same_operation_key_with_different_content_is_not_both_successful()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.PauseCommits(2);
        var service = new AccountOpeningService(store);
        var key = Guid.NewGuid();
        var first = service.OpenAsync(Command("event-1", AccountKind.Person, "First") with { OperationKey = key });
        var second = service.OpenAsync(Command("event-1", AccountKind.Business, "Second") with { OperationKey = key });

        await store.CommitsArrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.ReleaseCommits();
        var results = await Task.WhenAll(first, second);

        Assert.AreEqual(1, results.Count(result => result.Kind == AccountOpeningResultKind.Opened));
        Assert.AreEqual(1, results.Count(result => result.Error == AccountOpeningErrorCode.IdempotencyConflict));
        Assert.AreEqual(1, store.Mutations.Count);
    }

    [TestMethod]
    public async Task Unknown_commit_result_is_resolved_from_settled_operation_without_duplicate()
    {
        var store = new LockingAtomicAccountOpeningStore();
        var command = Command("event-1", AccountKind.Person, "Ambiguous");
        store.ReturnOutcomeUnknownAfterCommit(command.OperationKey);
        var service = new AccountOpeningService(store);

        var first = await service.OpenAsync(command);
        var retry = await service.OpenAsync(command);

        Assert.AreEqual(AccountOpeningResultKind.Opened, first.Kind);
        Assert.AreEqual(AccountOpeningResultKind.Opened, retry.Kind);
        Assert.AreEqual(first.Account, retry.Account);
        Assert.AreEqual(1, store.Mutations.Count);
        Assert.IsTrue(retry.Replayed);
    }

    [TestMethod]
    public async Task Commit_failure_known_to_happen_before_write_is_outcome_unknown()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.FailNextCommit();

        var result = await new AccountOpeningService(store).OpenAsync(
            Command("event-1", AccountKind.Person, "Temporary"));

        Assert.AreEqual(AccountOpeningResultKind.OutcomeUnknown, result.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.CommitOutcomeUnknown, result.Error);
        Assert.AreEqual(0, store.Mutations.Count);
    }

    [TestMethod]
    public async Task Business_rejection_is_settled_and_replayed_without_a_second_mutation()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.SetCounter(1000);
        var service = new AccountOpeningService(store);
        var command = Command("event-1", AccountKind.Person, "No number");

        var first = await service.OpenAsync(command);
        var replay = await service.OpenAsync(command);

        Assert.AreEqual(AccountOpeningResultKind.Rejected, first.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.AccountNumbersExhausted, first.Error);
        Assert.AreEqual(AccountOpeningResultKind.Rejected, replay.Kind);
        Assert.IsTrue(replay.Replayed);
        Assert.AreEqual(0, store.Mutations.Count);
        Assert.AreEqual(1, store.Decisions.Count);
        Assert.AreEqual(AccountOpeningStoredDecisionKind.Rejected, store.Decisions.Single().Kind);
    }

    [TestMethod]
    public async Task Ambiguous_commit_that_cannot_be_read_is_reported_as_outcome_unknown()
    {
        var store = new LockingAtomicAccountOpeningStore();
        var command = Command("event-1", AccountKind.Person, "Unknown");
        store.ReturnOutcomeUnknownAfterCommit(command.OperationKey, failResolutionRead: true);

        var result = await new AccountOpeningService(store).OpenAsync(command);

        Assert.AreEqual(AccountOpeningResultKind.OutcomeUnknown, result.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.CommitOutcomeUnknown, result.Error);
        Assert.AreEqual(1, store.Mutations.Count);
    }

    [TestMethod]
    public async Task Conflict_retry_limit_is_outcome_unknown_and_does_not_settle_rejection()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.AlwaysFailConditions();

        var result = await new AccountOpeningService(store).OpenAsync(
            Command("event-1", AccountKind.Person, "Contended"));

        Assert.AreEqual(AccountOpeningResultKind.OutcomeUnknown, result.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.ConcurrencyFailure, result.Error);
        Assert.AreEqual(0, store.Mutations.Count);
        Assert.AreEqual(0, store.Decisions.Count);
    }

    [TestMethod]
    public async Task Unresolved_read_failure_is_explicit_and_never_success()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.FailNextRead();

        var result = await new AccountOpeningService(store).OpenAsync(
            Command("event-1", AccountKind.Person, "Read failed"));

        Assert.AreEqual(AccountOpeningResultKind.OutcomeUnknown, result.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.ReadUnavailable, result.Error);
        Assert.AreEqual(0, store.Mutations.Count);
    }

    [TestMethod]
    public async Task Name_claim_hash_collision_is_not_reported_as_duplicate_name()
    {
        var store = new LockingAtomicAccountOpeningStore();
        store.CollideNextRead();

        var result = await new AccountOpeningService(store).OpenAsync(
            Command("event-1", AccountKind.Person, "Collision"));

        Assert.AreEqual(AccountOpeningResultKind.OutcomeUnknown, result.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.StoreContractViolation, result.Error);
        Assert.AreEqual(0, store.Decisions.Count);
        Assert.AreEqual(0, store.Mutations.Count);
    }

    private static OpenAccountCommand Command(string eventId, AccountKind kind, string name) =>
        new(Admin, Guid.NewGuid(), eventId, kind, name, false);

    private static OpenAccountCommand Command(
        string eventId,
        string name,
        AccountKind kind,
        AccountOpeningActor actor) =>
        new(actor, Guid.NewGuid(), eventId, kind, name, false);
}
