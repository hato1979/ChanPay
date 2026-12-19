using System.Numerics;
using ChanPay.Domain;

namespace ChanPay.Application.Tests;

[TestClass]
public sealed class TransactionApplicationServiceTests
{
    [TestMethod]
    public async Task Payment_salary_deposit_and_withdrawal_commit_balances_and_history_atomically()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);

        var payment = await service.ExecuteAsync(Payment("person-1"));
        var salary = await service.ExecuteAsync(Salary("employee-1", "25"));
        var deposit = await service.ExecuteAsync(Deposit("person-1", "7"));
        var withdrawal = await service.ExecuteAsync(Withdrawal("employee-1", "10"));

        Assert.IsTrue(new[] { payment, salary, deposit, withdrawal }.All(
            item => item.Kind == TransactionApplicationResultKind.Succeeded));
        Assert.AreEqual(BigInteger.Parse("287"), store.Account("person-1").Balance);
        Assert.AreEqual(BigInteger.Parse("195"), store.Account("store-1").Balance);
        Assert.AreEqual(BigInteger.Parse("315"), store.Account("employee-1").Balance);
        Assert.AreEqual(BigInteger.Parse("100"), store.Account("company-2").Balance);
        CollectionAssert.AreEqual(
            new[] { TransactionKind.Payment, TransactionKind.Salary, TransactionKind.Deposit, TransactionKind.Withdrawal },
            store.History.Select(item => item.Kind).ToArray());
    }

    [TestMethod]
    public async Task Reversal_refunds_full_original_amount_even_when_recipient_has_insufficient_balance()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);
        var payment = await service.ExecuteAsync(Payment("person-1", "100"));
        await service.ExecuteAsync(new SalaryTransactionCommand(
            StoreActor(), Guid.NewGuid(), "event-1", "employee-1", "290"));

        var reversal = await service.ExecuteAsync(Reversal(payment.TransactionId!));

        Assert.AreEqual(TransactionApplicationResultKind.Succeeded, reversal.Kind);
        Assert.AreEqual(BigInteger.Parse("300"), store.Account("person-1").Balance);
        Assert.AreEqual(BigInteger.Zero, store.Account("store-1").Balance);
        var reversalHistory = store.History.Single(item => item.Kind == TransactionKind.Reversal);
        Assert.AreEqual(BigInteger.Parse("100"), reversalHistory.Amount.Value);
        Assert.AreEqual(BigInteger.Parse("10"), reversalHistory.DebitedFromOriginalRecipient);
        Assert.AreEqual(payment.TransactionId, reversalHistory.OriginalTransactionId);
        Assert.IsTrue(store.Transaction(payment.TransactionId!).IsReversed);
    }

    [TestMethod]
    public async Task Reversal_rejects_non_reversible_kinds_and_already_reversed_originals()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);
        var deposit = await service.ExecuteAsync(Deposit("person-1", "10"));
        var withdrawal = await service.ExecuteAsync(Withdrawal("person-1", "5"));
        var payment = await service.ExecuteAsync(Payment("person-1", "20"));
        var firstReversal = await service.ExecuteAsync(Reversal(payment.TransactionId!));

        var depositReversal = await service.ExecuteAsync(Reversal(deposit.TransactionId!));
        var withdrawalReversal = await service.ExecuteAsync(Reversal(withdrawal.TransactionId!));
        var reversalReversal = await service.ExecuteAsync(Reversal(firstReversal.TransactionId!));
        var duplicateReversal = await service.ExecuteAsync(Reversal(payment.TransactionId!));

        Assert.AreEqual(TransactionApplicationErrorCode.ReversalNotAllowed, depositReversal.Error);
        Assert.AreEqual(TransactionApplicationErrorCode.ReversalNotAllowed, withdrawalReversal.Error);
        Assert.AreEqual(TransactionApplicationErrorCode.ReversalNotAllowed, reversalReversal.Error);
        Assert.AreEqual(TransactionApplicationErrorCode.AlreadyReversed, duplicateReversal.Error);
    }

    [TestMethod]
    public async Task Foreign_event_reversal_does_not_disclose_transaction_kind_or_reversal_state()
    {
        var store = StandardStore();
        store.AddAccount("event-2", "banker-2", AccountKind.Person, 100, "bank-2", bankRole: true);
        var service = new TransactionApplicationService(store);
        var deposit = await service.ExecuteAsync(Deposit("person-1", "10"));
        var payment = await service.ExecuteAsync(Payment("person-1", "10"));
        await service.ExecuteAsync(Reversal(payment.TransactionId!));
        var actor = new TransactionApplicationActor.BankEmployee("bank-2", "event-2", "banker-2");

        var foreignDeposit = await service.ExecuteAsync(new ReversalTransactionCommand(actor, Guid.NewGuid(), "event-2", deposit.TransactionId!));
        var foreignReversedPayment = await service.ExecuteAsync(new ReversalTransactionCommand(actor, Guid.NewGuid(), "event-2", payment.TransactionId!));

        Assert.AreEqual(TransactionApplicationErrorCode.EventMismatch, foreignDeposit.Error);
        Assert.AreEqual(TransactionApplicationErrorCode.EventMismatch, foreignReversedPayment.Error);
    }

    [TestMethod]
    public async Task Event_boundary_and_account_kinds_are_rejected_without_mutation()
    {
        var store = StandardStore();
        store.AddAccount("event-2", "foreign-person", AccountKind.Person, 500);
        var service = new TransactionApplicationService(store);

        var crossEvent = await service.ExecuteAsync(new PaymentTransactionCommand(
            StoreActor(), Guid.NewGuid(), "event-1", "foreign-person", "20"));
        var wrongKind = await service.ExecuteAsync(new SalaryTransactionCommand(
            StoreActor(), Guid.NewGuid(), "event-1", "store-1", "20"));

        Assert.AreEqual(TransactionApplicationErrorCode.EventMismatch, crossEvent.Error);
        Assert.AreEqual(TransactionApplicationErrorCode.WrongAccountKind, wrongKind.Error);
        Assert.AreEqual(BigInteger.Parse("500"), store.Account("foreign-person").Balance);
        Assert.AreEqual(BigInteger.Parse("200"), store.Account("store-1").Balance);
        Assert.AreEqual(0, store.History.Count);
    }

    [TestMethod]
    public async Task Transfer_rejects_accounts_from_an_event_other_than_command_even_if_actor_metadata_matches()
    {
        var store = StandardStore();
        store.AddAccount("event-2", "foreign-person-2", AccountKind.Person, 500);
        store.AddAccount(
            "event-2",
            "foreign-store-2",
            AccountKind.Business,
            50,
            "inconsistent-store-actor",
            actorEventId: "event-1");
        var actor = new TransactionApplicationActor.Store(
            "inconsistent-store-actor",
            "event-1",
            "foreign-store-2");
        var service = new TransactionApplicationService(store);

        var result = await service.ExecuteAsync(new PaymentTransactionCommand(
            actor,
            Guid.NewGuid(),
            "event-1",
            "foreign-person-2",
            "20"));

        Assert.AreEqual(TransactionApplicationResultKind.Rejected, result.Kind);
        Assert.AreEqual(TransactionApplicationErrorCode.EventMismatch, result.Error);
        Assert.AreEqual(BigInteger.Parse("500"), store.Account("foreign-person-2").Balance);
        Assert.AreEqual(BigInteger.Parse("50"), store.Account("foreign-store-2").Balance);
        Assert.AreEqual(0, store.History.Count);
    }

    [TestMethod]
    public async Task Invalid_store_or_bank_employee_identity_fields_are_rejected_without_reading()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);
        var invalidStore = new TransactionApplicationActor.Store("store-actor", null!, "store-1");
        var invalidEmployee = new TransactionApplicationActor.BankEmployee("bank-1", "event-1", "   ");

        var storeResult = await service.ExecuteAsync(new PaymentTransactionCommand(
            invalidStore,
            Guid.NewGuid(),
            "event-1",
            "person-1",
            "20"));
        var employeeResult = await service.ExecuteAsync(new DepositTransactionCommand(
            invalidEmployee,
            Guid.NewGuid(),
            "event-1",
            "person-1",
            "20"));

        Assert.AreEqual(TransactionApplicationErrorCode.InvalidInput, storeResult.Error);
        Assert.AreEqual(TransactionApplicationErrorCode.InvalidInput, employeeResult.Error);
        Assert.AreEqual(0, store.History.Count);
    }

    [TestMethod]
    public async Task Cash_operation_and_reversal_cannot_cross_event_boundary()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);
        var payment = await service.ExecuteAsync(Payment("person-1", "10"));

        var deposit = await service.ExecuteAsync(Deposit("company-2", "20"));
        var reversal = await service.ExecuteAsync(new ReversalTransactionCommand(
            new TransactionApplicationActor.Admin("admin"),
            Guid.NewGuid(),
            "event-2",
            payment.TransactionId!));

        Assert.AreEqual(TransactionApplicationErrorCode.EventMismatch, deposit.Error);
        Assert.AreEqual(TransactionApplicationErrorCode.EventMismatch, reversal.Error);
        Assert.AreEqual(BigInteger.Parse("100"), store.Account("company-2").Balance);
        Assert.AreEqual(1, store.History.Count);
        Assert.IsFalse(store.Transaction(payment.TransactionId!).IsReversed);
    }

    [TestMethod]
    public async Task Same_operation_key_concurrent_execution_commits_once_and_replays()
    {
        var store = StandardStore();
        store.PauseCommits(8);
        var service = new TransactionApplicationService(store);
        var command = Payment("person-1") with { OperationKey = Guid.NewGuid() };
        var operations = Enumerable.Range(0, 8).Select(_ => service.ExecuteAsync(command)).ToArray();

        await store.CommitsArrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.ReleaseCommits();
        var results = await Task.WhenAll(operations);

        Assert.AreEqual(TransactionApplicationResultKind.Succeeded, results[0].Kind);
        Assert.AreEqual(1, results.Select(item => item.TransactionId).Distinct().Count());
        Assert.AreEqual(1, store.History.Count);
        Assert.AreEqual(BigInteger.Parse("280"), store.Account("person-1").Balance);
        Assert.AreEqual(BigInteger.Parse("220"), store.Account("store-1").Balance);
    }

    [TestMethod]
    public async Task Same_operation_key_with_different_request_conflicts()
    {
        var store = StandardStore();
        store.PauseCommits(2);
        var service = new TransactionApplicationService(store);
        var key = Guid.NewGuid();
        var first = service.ExecuteAsync(Payment("person-1", "10") with { OperationKey = key });
        var second = service.ExecuteAsync(Payment("person-1", "11") with { OperationKey = key });

        await store.CommitsArrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.ReleaseCommits();
        var results = await Task.WhenAll(first, second);

        Assert.AreEqual(1, results.Count(item => item.Kind == TransactionApplicationResultKind.Succeeded));
        Assert.AreEqual(1, results.Count(item => item.Error == TransactionApplicationErrorCode.IdempotencyConflict));
        Assert.AreEqual(1, store.History.Count);
    }

    [TestMethod]
    public async Task Concurrent_reversal_with_different_keys_has_one_winner()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);
        var payment = await service.ExecuteAsync(Payment("person-1", "100"));
        store.PauseCommits(2);
        var reversals = new[]
        {
            service.ExecuteAsync(Reversal(payment.TransactionId!)),
            service.ExecuteAsync(Reversal(payment.TransactionId!))
        };

        await store.CommitsArrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.ReleaseCommits();
        var results = await Task.WhenAll(reversals);

        Assert.AreEqual(1, results.Count(item => item.Kind == TransactionApplicationResultKind.Succeeded));
        Assert.AreEqual(1, results.Count(item => item.Error == TransactionApplicationErrorCode.AlreadyReversed));
        Assert.AreEqual(1, store.History.Count(item => item.Kind == TransactionKind.Reversal));
        Assert.AreEqual(BigInteger.Parse("300"), store.Account("person-1").Balance);
    }

    [TestMethod]
    public async Task Concurrent_balance_competition_revalidates_and_prevents_overdraft()
    {
        var store = StandardStore();
        store.PauseCommits(2);
        var service = new TransactionApplicationService(store);
        var first = service.ExecuteAsync(Payment("employee-1", "250"));
        var second = service.ExecuteAsync(Payment("employee-1", "250"));

        await store.CommitsArrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.ReleaseCommits();
        var results = await Task.WhenAll(first, second);

        Assert.AreEqual(1, results.Count(item => item.Kind == TransactionApplicationResultKind.Succeeded));
        Assert.AreEqual(1, results.Count(item => item.Error == TransactionApplicationErrorCode.InsufficientFunds));
        Assert.AreEqual(BigInteger.Parse("50"), store.Account("employee-1").Balance);
        Assert.AreEqual(BigInteger.Parse("450"), store.Account("store-1").Balance);
        Assert.AreEqual(1, store.History.Count);
    }

    [TestMethod]
    public async Task Bank_role_revocation_during_commit_is_conditioned_and_operation_is_not_applied()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);
        var actor = new TransactionApplicationActor.BankEmployee("bank-1", "event-1", "banker-1");
        var command = new DepositTransactionCommand(actor, Guid.NewGuid(), "event-1", "person-1", "50");
        store.PauseCommits(1);

        var operation = service.ExecuteAsync(command);
        await store.CommitsArrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.SetBankRole("bank-1", false);
        store.ReleaseCommits();
        var result = await operation;

        Assert.AreEqual(TransactionApplicationResultKind.Rejected, result.Kind);
        Assert.AreEqual(TransactionApplicationErrorCode.Forbidden, result.Error);
        Assert.AreEqual(BigInteger.Parse("300"), store.Account("person-1").Balance);
        Assert.AreEqual(0, store.History.Count);
    }

    [TestMethod]
    public async Task Previously_committed_result_is_not_replayed_after_bank_role_revocation()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);
        var actor = new TransactionApplicationActor.BankEmployee("bank-1", "event-1", "banker-1");
        var command = new DepositTransactionCommand(actor, Guid.NewGuid(), "event-1", "person-1", "50");
        var first = await service.ExecuteAsync(command);
        store.SetBankRole("bank-1", false);

        var replay = await service.ExecuteAsync(command);

        Assert.AreEqual(TransactionApplicationResultKind.Succeeded, first.Kind);
        Assert.AreEqual(TransactionApplicationResultKind.Rejected, replay.Kind);
        Assert.AreEqual(TransactionApplicationErrorCode.Forbidden, replay.Error);
        Assert.AreEqual(1, store.History.Count);
    }

    [TestMethod]
    public async Task Unknown_commit_is_resolved_from_operation_and_subsequent_retry_does_not_duplicate()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);
        var command = Payment("person-1") with { OperationKey = Guid.NewGuid() };
        store.ReturnOutcomeUnknownAfterCommit(command.OperationKey);

        var first = await service.ExecuteAsync(command);
        var retry = await service.ExecuteAsync(command);

        Assert.AreEqual(TransactionApplicationResultKind.Succeeded, first.Kind);
        Assert.AreEqual(TransactionApplicationResultKind.Succeeded, retry.Kind);
        Assert.IsTrue(retry.Replayed);
        Assert.AreEqual(first.TransactionId, retry.TransactionId);
        Assert.AreEqual(1, store.History.Count);
    }

    [TestMethod]
    public async Task Commit_that_cannot_be_resolved_is_outcome_unknown_never_rejected()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);
        var command = Payment("person-1") with { OperationKey = Guid.NewGuid() };
        store.ReturnOutcomeUnknownAfterCommit(command.OperationKey, failResolutionRead: true);

        var result = await service.ExecuteAsync(command);

        Assert.AreEqual(TransactionApplicationResultKind.OutcomeUnknown, result.Kind);
        Assert.AreEqual(TransactionApplicationErrorCode.CommitOutcomeUnknown, result.Error);
        Assert.AreEqual(1, store.History.Count);
    }

    [TestMethod]
    public async Task Read_failure_is_outcome_unknown_even_if_same_operation_later_succeeds()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);
        var command = Payment("person-1") with { OperationKey = Guid.NewGuid() };
        store.FailNextRead();

        var unknown = await service.ExecuteAsync(command);
        var settled = await service.ExecuteAsync(command);

        Assert.AreEqual(TransactionApplicationResultKind.OutcomeUnknown, unknown.Kind);
        Assert.AreEqual(TransactionApplicationErrorCode.ReadUnavailable, unknown.Error);
        Assert.AreEqual(TransactionApplicationResultKind.Succeeded, settled.Kind);
        Assert.AreEqual(1, store.History.Count);
    }

    [TestMethod]
    public async Task Fake_store_validation_failure_does_not_partially_apply_mutation()
    {
        var store = StandardStore();
        PointAmount.TryParse("1", out var amount);
        var validReplacement = store.Account("person-1").WithBalance(299);
        var invalidReplacement = new AccountState("event-1", "missing", AccountKind.Person, 1);
        var commit = new TransactionApplicationCommit(
            new TransactionApplicationStoreOperation("admin", Guid.NewGuid().ToString("D"), "hash"),
            null,
            [],
            null,
            new TransactionApplicationMutation(
                [validReplacement, invalidReplacement],
                new TransactionApplicationHistoryEntry(
                    "history-invalid",
                    "event-1",
                    TransactionKind.Payment,
                    DateTimeOffset.UtcNow,
                    amount!,
                    validReplacement.Reference,
                    null,
                    null,
                    null),
                null,
                null),
            null);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => store.CommitAsync(commit));

        Assert.AreEqual(BigInteger.Parse("300"), store.Account("person-1").Balance);
        Assert.AreEqual(0, store.History.Count);
        Assert.IsNull(store.Operation("admin", Guid.Parse(commit.Operation.OperationKey)));
    }

    [TestMethod]
    public async Task Fake_store_duplicate_history_id_does_not_apply_account_changes()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);
        var existing = await service.ExecuteAsync(Payment("person-1"));
        PointAmount.TryParse("1", out var amount);
        var replacement = store.Account("person-1").WithBalance(299);
        var commit = new TransactionApplicationCommit(
            new TransactionApplicationStoreOperation("admin", Guid.NewGuid().ToString("D"), "hash"),
            null,
            [],
            null,
            new TransactionApplicationMutation(
                [replacement],
                new TransactionApplicationHistoryEntry(
                    existing.TransactionId!,
                    "event-1",
                    TransactionKind.Deposit,
                    DateTimeOffset.UtcNow,
                    amount!,
                    null,
                    replacement.Reference,
                    null,
                    null),
                null,
                null),
            null);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => store.CommitAsync(commit));

        Assert.AreEqual(BigInteger.Parse("280"), store.Account("person-1").Balance);
        Assert.AreEqual(1, store.History.Count);
        Assert.IsNull(store.Operation("admin", Guid.Parse(commit.Operation.OperationKey)));
    }

    [TestMethod]
    public async Task Bank_employee_cannot_operate_in_another_event()
    {
        var store = StandardStore();
        var service = new TransactionApplicationService(store);
        var actor = new TransactionApplicationActor.BankEmployee("bank-1", "event-1", "banker-1");
        var command = new DepositTransactionCommand(actor, Guid.NewGuid(), "event-2", "company-2", "5");

        var result = await service.ExecuteAsync(command);

        Assert.AreEqual(TransactionApplicationResultKind.Rejected, result.Kind);
        Assert.AreEqual(TransactionApplicationErrorCode.Forbidden, result.Error);
        Assert.AreEqual(0, store.History.Count);
    }

    private static TransactionApplicationFakeStore StandardStore()
    {
        var store = new TransactionApplicationFakeStore();
        store.AddAccount("event-1", "person-1", AccountKind.Person, 300, "person-actor");
        store.AddAccount("event-1", "employee-1", AccountKind.Person, 300, "employee-actor");
        store.AddAccount("event-1", "banker-1", AccountKind.Person, 100, "bank-1", bankRole: true);
        store.AddAccount("event-1", "store-1", AccountKind.Business, 200, "store-actor");
        store.AddAccount("event-2", "company-2", AccountKind.Business, 100);
        return store;
    }

    private static TransactionApplicationActor.Store StoreActor() =>
        new("store-actor", "event-1", "store-1");

    private static PaymentTransactionCommand Payment(string payerNumber, string amount = "20") =>
        new(StoreActor(), Guid.NewGuid(), "event-1", payerNumber, amount);

    private static SalaryTransactionCommand Salary(string recipientNumber, string amount = "20") =>
        new(StoreActor(), Guid.NewGuid(), "event-1", recipientNumber, amount);

    private static DepositTransactionCommand Deposit(string accountNumber, string amount = "20") =>
        new(new TransactionApplicationActor.Admin("admin"), Guid.NewGuid(), "event-1", accountNumber, amount);

    private static WithdrawalTransactionCommand Withdrawal(string accountNumber, string amount = "20") =>
        new(new TransactionApplicationActor.Admin("admin"), Guid.NewGuid(), "event-1", accountNumber, amount);

    private static ReversalTransactionCommand Reversal(string originalTransactionId) =>
        new(new TransactionApplicationActor.Admin("admin"), Guid.NewGuid(), "event-1", originalTransactionId);
}
