using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ChanPay.Domain;

namespace ChanPay.Application;

public sealed class TransactionApplicationService
{
    private const int MaximumConflictRetries = 64;
    private readonly ITransactionApplicationStore _store;
    private readonly TimeProvider _timeProvider;

    public TransactionApplicationService(
        ITransactionApplicationStore store,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<TransactionApplicationResult> ExecuteAsync(
        TransactionApplicationCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var invalid = ValidateInput(command);
        if (invalid is not null)
        {
            return TransactionApplicationResult.Rejected(invalid.Value);
        }

        var requestHash = CreateRequestHash(command);
        var operationKey = command.OperationKey.ToString("D", CultureInfo.InvariantCulture);
        for (var attempt = 0; attempt < MaximumConflictRetries; attempt++)
        {
            var read = await ReadAsync(command, operationKey, cancellationToken).ConfigureAwait(false);
            if (read.Status != TransactionApplicationReadStatus.Succeeded || read.Snapshot is null)
            {
                return TransactionApplicationResult.Unknown(TransactionApplicationErrorCode.ReadUnavailable);
            }

            var snapshot = read.Snapshot;
            if (!IsAuthorized(snapshot.Actor, command))
            {
                return TransactionApplicationResult.Rejected(TransactionApplicationErrorCode.Forbidden);
            }

            var existing = ResolveExisting(snapshot.Operation, requestHash);
            if (existing is not null)
            {
                return existing;
            }

            var preparation = Prepare(command, snapshot, operationKey);
            var commit = BuildCommit(command, snapshot, preparation, operationKey, requestHash);
            var committed = await _store.CommitAsync(commit, cancellationToken).ConfigureAwait(false);
            switch (committed.Status)
            {
                case TransactionApplicationCommitStatus.Committed:
                    return ResolveCommitted(committed.Decision, requestHash);
                case TransactionApplicationCommitStatus.ConditionFailed:
                    continue;
                case TransactionApplicationCommitStatus.FailedBeforeCommit:
                case TransactionApplicationCommitStatus.OutcomeUnknown:
                    return await ResolveOutcomeAsync(
                        command,
                        operationKey,
                        requestHash,
                        cancellationToken).ConfigureAwait(false);
                default:
                    return TransactionApplicationResult.Unknown(
                        TransactionApplicationErrorCode.StoreContractViolation);
            }
        }

        return TransactionApplicationResult.Unknown(TransactionApplicationErrorCode.ConcurrencyFailure);
    }

    private Task<TransactionApplicationReadResult> ReadAsync(
        TransactionApplicationCommand command,
        string operationKey,
        CancellationToken cancellationToken)
    {
        var request = new TransactionApplicationReadRequest(
            command.Actor.ActorId,
            operationKey,
            command.EventId,
            GetAccountNumbers(command),
            command is ReversalTransactionCommand reversal ? reversal.OriginalTransactionId : null);
        return _store.ReadAsync(request, cancellationToken);
    }

    private Preparation Prepare(
        TransactionApplicationCommand command,
        TransactionApplicationSnapshot snapshot,
        string operationKey)
    {
        return command switch
        {
            PaymentTransactionCommand payment => PrepareTransfer(
                command,
                snapshot,
                payment.PayerAccountNumber,
                GetStoreAccountNumber(command.Actor),
                TransactionKind.Payment,
                operationKey),
            SalaryTransactionCommand salary => PrepareTransfer(
                command,
                snapshot,
                GetStoreAccountNumber(command.Actor),
                salary.RecipientAccountNumber,
                TransactionKind.Salary,
                operationKey),
            DepositTransactionCommand deposit => PrepareCash(
                command,
                snapshot,
                deposit.AccountNumber,
                TransactionKind.Deposit,
                operationKey),
            WithdrawalTransactionCommand withdrawal => PrepareCash(
                command,
                snapshot,
                withdrawal.AccountNumber,
                TransactionKind.Withdrawal,
                operationKey),
            ReversalTransactionCommand reversal => PrepareReversal(command, snapshot, reversal, operationKey),
            _ => Preparation.Reject(TransactionApplicationErrorCode.InvalidInput)
        };
    }

    private Preparation PrepareTransfer(
        TransactionApplicationCommand command,
        TransactionApplicationSnapshot snapshot,
        string payerNumber,
        string recipientNumber,
        TransactionKind kind,
        string operationKey)
    {
        var payer = FindAccount(snapshot, payerNumber);
        var recipient = FindAccount(snapshot, recipientNumber);
        if (payer is null || recipient is null)
        {
            return Preparation.Reject(TransactionApplicationErrorCode.AccountNotFound);
        }
        if (!payer.State.EventId.Equals(command.EventId, StringComparison.Ordinal) ||
            !recipient.State.EventId.Equals(command.EventId, StringComparison.Ordinal))
        {
            return Preparation.Reject(TransactionApplicationErrorCode.EventMismatch);
        }

        var calculation = kind == TransactionKind.Payment
            ? TransactionCalculator.Payment(payer.State, recipient.State, command.Amount)
            : TransactionCalculator.Salary(payer.State, recipient.State, command.Amount);
        if (!calculation.IsSuccess)
        {
            return Preparation.Reject(MapDomainError(calculation.Error!.Code));
        }

        var changes = calculation.Value;
        var history = CreateHistory(
            command,
            operationKey,
            kind,
            changes.Amount,
            changes.Payer.Reference,
            changes.Recipient.Reference,
            null,
            null);
        return Preparation.Succeed(new TransactionApplicationMutation(
            [changes.Payer, changes.Recipient], history, null, null));
    }

    private Preparation PrepareCash(
        TransactionApplicationCommand command,
        TransactionApplicationSnapshot snapshot,
        string accountNumber,
        TransactionKind kind,
        string operationKey)
    {
        var account = FindAccount(snapshot, accountNumber);
        if (account is null)
        {
            return Preparation.Reject(TransactionApplicationErrorCode.AccountNotFound);
        }
        if (!account.State.EventId.Equals(command.EventId, StringComparison.Ordinal))
        {
            return Preparation.Reject(TransactionApplicationErrorCode.EventMismatch);
        }

        var calculation = kind == TransactionKind.Deposit
            ? TransactionCalculator.Deposit(account.State, command.Amount)
            : TransactionCalculator.Withdrawal(account.State, command.Amount);
        if (!calculation.IsSuccess)
        {
            return Preparation.Reject(MapDomainError(calculation.Error!.Code));
        }

        var changes = calculation.Value;
        var history = CreateHistory(
            command,
            operationKey,
            kind,
            changes.Amount,
            kind == TransactionKind.Deposit ? null : changes.Account.Reference,
            kind == TransactionKind.Deposit ? changes.Account.Reference : null,
            null,
            null);
        return Preparation.Succeed(new TransactionApplicationMutation(
            [changes.Account], history, null, null));
    }

    private Preparation PrepareReversal(
        TransactionApplicationCommand command,
        TransactionApplicationSnapshot snapshot,
        ReversalTransactionCommand reversal,
        string operationKey)
    {
        var storedOriginal = snapshot.OriginalTransaction;
        if (!snapshot.OriginalTransactionExists || storedOriginal is null)
        {
            return Preparation.Reject(TransactionApplicationErrorCode.OriginalTransactionNotFound);
        }

        var original = storedOriginal.Transaction;
        if (!original.EventId.Equals(command.EventId, StringComparison.Ordinal))
        {
            return Preparation.Reject(TransactionApplicationErrorCode.EventMismatch);
        }
        if (original.Kind is not (TransactionKind.Payment or TransactionKind.Salary))
        {
            return Preparation.Reject(TransactionApplicationErrorCode.ReversalNotAllowed);
        }
        if (original.IsReversed)
        {
            return Preparation.Reject(TransactionApplicationErrorCode.AlreadyReversed);
        }
        if (original.Payer is null || original.Recipient is null)
        {
            return Preparation.Reject(TransactionApplicationErrorCode.AccountMismatch);
        }

        var payer = FindAccount(snapshot, original.Payer.Value.Number);
        var recipient = FindAccount(snapshot, original.Recipient.Value.Number);
        if (payer is null || recipient is null)
        {
            return Preparation.Reject(TransactionApplicationErrorCode.AccountMismatch);
        }

        var calculation = TransactionCalculator.Reverse(original, payer.State, recipient.State);
        if (!calculation.IsSuccess)
        {
            return Preparation.Reject(MapDomainError(calculation.Error!.Code));
        }

        var changes = calculation.Value;
        var reversedOriginal = original with { IsReversed = true };
        var history = CreateHistory(
            command,
            operationKey,
            TransactionKind.Reversal,
            changes.RefundedAmount,
            changes.OriginalRecipient.Reference,
            changes.OriginalPayer.Reference,
            reversal.OriginalTransactionId,
            changes.DebitedFromRecipient);
        return Preparation.Succeed(new TransactionApplicationMutation(
            [changes.OriginalPayer, changes.OriginalRecipient],
            history,
            reversedOriginal,
            storedOriginal.Version));
    }

    private TransactionApplicationCommit BuildCommit(
        TransactionApplicationCommand command,
        TransactionApplicationSnapshot snapshot,
        Preparation preparation,
        string operationKey,
        string requestHash)
    {
        var expectedAccounts = ExpectedAccounts(command, snapshot);
        var expectedOriginal = command is ReversalTransactionCommand reversal
            ? new TransactionApplicationExpectedTransaction(
                reversal.OriginalTransactionId,
                snapshot.OriginalTransactionExists,
                snapshot.OriginalTransaction?.Version)
            : null;

        return new TransactionApplicationCommit(
            new TransactionApplicationStoreOperation(
                command.Actor.ActorId,
                operationKey,
                requestHash),
            ExpectedActor(command, snapshot.Actor),
            expectedAccounts,
            expectedOriginal,
            preparation.Mutation,
            preparation.Error);
    }

    private static IReadOnlyList<TransactionApplicationExpectedAccount> ExpectedAccounts(
        TransactionApplicationCommand command,
        TransactionApplicationSnapshot snapshot)
    {
        var numbers = GetAccountNumbers(command).ToList();
        var original = snapshot.OriginalTransaction?.Transaction;
        if (original?.Payer is not null)
        {
            numbers.Add(original.Payer.Value.Number);
        }
        if (original?.Recipient is not null)
        {
            numbers.Add(original.Recipient.Value.Number);
        }

        return numbers
            .Distinct(StringComparer.Ordinal)
            .Select(number =>
            {
                var account = FindAccount(snapshot, number);
                return new TransactionApplicationExpectedAccount(
                    account?.State.EventId ?? command.EventId,
                    number,
                    account is not null,
                    account?.Version);
            })
            .ToArray();
    }

    private static TransactionApplicationExpectedActor? ExpectedActor(
        TransactionApplicationCommand command,
        TransactionApplicationStoreActor actor) => command.Actor is TransactionApplicationActor.Admin
            ? null
            : new TransactionApplicationExpectedActor(
                command.Actor.ActorId,
                actor.Exists,
                actor.EventId,
                actor.AccountNumber,
                actor.Permission,
                actor.Version);

    private static TransactionApplicationResult? ResolveExisting(
        TransactionApplicationStoredDecision? operation,
        string requestHash)
    {
        if (operation is null)
        {
            return null;
        }

        if (!string.Equals(operation.RequestHash, requestHash, StringComparison.Ordinal))
        {
            return TransactionApplicationResult.Rejected(TransactionApplicationErrorCode.IdempotencyConflict);
        }

        return operation.Kind switch
        {
            TransactionApplicationStoredDecisionKind.Succeeded when operation.TransactionId is not null =>
                TransactionApplicationResult.Succeeded(operation.TransactionId, replayed: true),
            TransactionApplicationStoredDecisionKind.Rejected when operation.Error is not null =>
                TransactionApplicationResult.Rejected(operation.Error.Value, replayed: true),
            _ => TransactionApplicationResult.Unknown(TransactionApplicationErrorCode.StoreContractViolation)
        };
    }

    private static TransactionApplicationResult ResolveCommitted(
        TransactionApplicationStoredDecision? decision,
        string requestHash)
    {
        var result = ResolveExisting(decision, requestHash)
            ?? TransactionApplicationResult.Unknown(TransactionApplicationErrorCode.StoreContractViolation);
        if (result.Kind == TransactionApplicationResultKind.Succeeded)
        {
            return TransactionApplicationResult.Succeeded(result.TransactionId!);
        }
        if (result.Kind == TransactionApplicationResultKind.Rejected)
        {
            return TransactionApplicationResult.Rejected(result.Error!.Value);
        }
        return result;
    }

    private async Task<TransactionApplicationResult> ResolveOutcomeAsync(
        TransactionApplicationCommand command,
        string operationKey,
        string requestHash,
        CancellationToken cancellationToken)
    {
        var read = await ReadAsync(command, operationKey, cancellationToken).ConfigureAwait(false);
        if (read.Status != TransactionApplicationReadStatus.Succeeded || read.Snapshot is null)
        {
            return TransactionApplicationResult.Unknown(
                TransactionApplicationErrorCode.CommitOutcomeUnknown);
        }

        if (!IsAuthorized(read.Snapshot.Actor, command))
        {
            return TransactionApplicationResult.Rejected(TransactionApplicationErrorCode.Forbidden);
        }

        return ResolveExisting(read.Snapshot.Operation, requestHash)
            ?? TransactionApplicationResult.Unknown(TransactionApplicationErrorCode.CommitOutcomeUnknown);
    }

    private static bool IsAuthorized(
        TransactionApplicationStoreActor actor,
        TransactionApplicationCommand command)
    {
        return command.Actor switch
        {
            TransactionApplicationActor.Admin => true,
            TransactionApplicationActor.Store store =>
                string.Equals(store.EventId, command.EventId, StringComparison.Ordinal) &&
                actor.Exists &&
                string.Equals(store.EventId, actor.EventId, StringComparison.Ordinal) &&
                string.Equals(store.BusinessAccountNumber, actor.AccountNumber, StringComparison.Ordinal) &&
                actor.Permission == TransactionApplicationActorPermission.Store,
            TransactionApplicationActor.BankEmployee employee =>
                string.Equals(employee.EventId, command.EventId, StringComparison.Ordinal) &&
                actor.Exists &&
                string.Equals(employee.EventId, actor.EventId, StringComparison.Ordinal) &&
                string.Equals(employee.AccountNumber, actor.AccountNumber, StringComparison.Ordinal) &&
                actor.Permission == TransactionApplicationActorPermission.AuthorizedBankEmployee,
            _ => false
        };
    }

    private static TransactionApplicationErrorCode? ValidateInput(TransactionApplicationCommand command)
    {
        if (command.Actor is null || string.IsNullOrWhiteSpace(command.Actor.ActorId) ||
            command.OperationKey == Guid.Empty || string.IsNullOrWhiteSpace(command.EventId))
        {
            return TransactionApplicationErrorCode.InvalidInput;
        }

        var invalidActor = command.Actor switch
        {
            TransactionApplicationActor.Store store =>
                string.IsNullOrWhiteSpace(store.EventId) ||
                string.IsNullOrWhiteSpace(store.BusinessAccountNumber),
            TransactionApplicationActor.BankEmployee employee =>
                string.IsNullOrWhiteSpace(employee.EventId) ||
                string.IsNullOrWhiteSpace(employee.AccountNumber),
            TransactionApplicationActor.Admin => false,
            _ => true
        };
        if (invalidActor)
        {
            return TransactionApplicationErrorCode.InvalidInput;
        }

        return command switch
        {
            PaymentTransactionCommand payment when string.IsNullOrWhiteSpace(payment.PayerAccountNumber) ||
                command.Actor is not TransactionApplicationActor.Store => TransactionApplicationErrorCode.InvalidInput,
            SalaryTransactionCommand salary when string.IsNullOrWhiteSpace(salary.RecipientAccountNumber) ||
                command.Actor is not TransactionApplicationActor.Store => TransactionApplicationErrorCode.InvalidInput,
            DepositTransactionCommand deposit when string.IsNullOrWhiteSpace(deposit.AccountNumber) ||
                !IsBank(command.Actor) => TransactionApplicationErrorCode.InvalidInput,
            WithdrawalTransactionCommand withdrawal when string.IsNullOrWhiteSpace(withdrawal.AccountNumber) ||
                !IsBank(command.Actor) => TransactionApplicationErrorCode.InvalidInput,
            ReversalTransactionCommand reversal when string.IsNullOrWhiteSpace(reversal.OriginalTransactionId) ||
                !IsBank(command.Actor) => TransactionApplicationErrorCode.InvalidInput,
            _ => null
        };
    }

    private static bool IsBank(TransactionApplicationActor actor) =>
        actor is TransactionApplicationActor.Admin or TransactionApplicationActor.BankEmployee;

    private static IReadOnlyList<string> GetAccountNumbers(TransactionApplicationCommand command) => command switch
    {
        PaymentTransactionCommand payment => [payment.PayerAccountNumber, GetStoreAccountNumber(command.Actor)],
        SalaryTransactionCommand salary => [GetStoreAccountNumber(command.Actor), salary.RecipientAccountNumber],
        DepositTransactionCommand deposit => [deposit.AccountNumber],
        WithdrawalTransactionCommand withdrawal => [withdrawal.AccountNumber],
        ReversalTransactionCommand => [],
        _ => []
    };

    private static string GetStoreAccountNumber(TransactionApplicationActor actor) =>
        actor is TransactionApplicationActor.Store store
            ? store.BusinessAccountNumber
            : throw new InvalidOperationException("A store actor is required.");

    private static TransactionApplicationStoreAccount? FindAccount(
        TransactionApplicationSnapshot snapshot,
        string number) => snapshot.Accounts.FirstOrDefault(
            account => account.State.Number.Equals(number, StringComparison.Ordinal));

    private TransactionApplicationHistoryEntry CreateHistory(
        TransactionApplicationCommand command,
        string operationKey,
        TransactionKind kind,
        PointAmount amount,
        AccountReference? payer,
        AccountReference? recipient,
        string? originalTransactionId,
        System.Numerics.BigInteger? debitedFromRecipient) =>
        new(
            CreateTransactionId(command.Actor.ActorId, operationKey),
            command.EventId,
            kind,
            _timeProvider.GetUtcNow(),
            amount,
            payer,
            recipient,
            originalTransactionId,
            debitedFromRecipient);

    private static TransactionApplicationErrorCode MapDomainError(DomainErrorCode error) => error switch
    {
        DomainErrorCode.InvalidAmount => TransactionApplicationErrorCode.InvalidAmount,
        DomainErrorCode.InsufficientFunds => TransactionApplicationErrorCode.InsufficientFunds,
        DomainErrorCode.EventMismatch => TransactionApplicationErrorCode.EventMismatch,
        DomainErrorCode.WrongAccountKind => TransactionApplicationErrorCode.WrongAccountKind,
        DomainErrorCode.ReversalNotAllowed => TransactionApplicationErrorCode.ReversalNotAllowed,
        DomainErrorCode.AlreadyReversed => TransactionApplicationErrorCode.AlreadyReversed,
        DomainErrorCode.AccountMismatch => TransactionApplicationErrorCode.AccountMismatch,
        _ => TransactionApplicationErrorCode.StoreContractViolation
    };

    private static string CreateTransactionId(string actorId, string operationKey) =>
        $"tx-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{actorId.Length}:{actorId}{operationKey}")))[..24]}";

    private static string CreateRequestHash(TransactionApplicationCommand command)
    {
        var values = new List<string>
        {
            "transaction-application-v1",
            command.GetType().Name,
            command.Actor.GetType().Name,
            command.Actor.ActorId,
            command.EventId,
            command.Amount ?? string.Empty
        };
        switch (command.Actor)
        {
            case TransactionApplicationActor.Store store:
                values.Add(store.EventId);
                values.Add(store.BusinessAccountNumber);
                break;
            case TransactionApplicationActor.BankEmployee employee:
                values.Add(employee.EventId);
                values.Add(employee.AccountNumber);
                break;
        }
        switch (command)
        {
            case PaymentTransactionCommand payment:
                values.Add(payment.PayerAccountNumber);
                break;
            case SalaryTransactionCommand salary:
                values.Add(salary.RecipientAccountNumber);
                break;
            case DepositTransactionCommand deposit:
                values.Add(deposit.AccountNumber);
                break;
            case WithdrawalTransactionCommand withdrawal:
                values.Add(withdrawal.AccountNumber);
                break;
            case ReversalTransactionCommand reversal:
                values.Add(reversal.OriginalTransactionId);
                break;
        }

        var bytes = Encoding.UTF8.GetBytes(string.Concat(
            values.Select(value => $"{Encoding.UTF8.GetByteCount(value)}:{value}")));
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private sealed record Preparation(
        TransactionApplicationMutation? Mutation,
        TransactionApplicationErrorCode? Error)
    {
        public static Preparation Succeed(TransactionApplicationMutation mutation) => new(mutation, null);
        public static Preparation Reject(TransactionApplicationErrorCode error) => new(null, error);
    }
}
