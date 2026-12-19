using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ChanPay.Domain;

namespace ChanPay.Application;

public sealed class AccountOpeningService
{
    private const int MaximumConflictRetries = 64;
    private readonly IAccountOpeningStore _store;

    public AccountOpeningService(IAccountOpeningStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public async Task<AccountOpeningResult> OpenAsync(
        OpenAccountCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var invalid = ValidateInput(command);
        if (invalid is not null)
        {
            return AccountOpeningResult.Rejected(invalid.Value);
        }

        var normalizedName = IdentifierCalculator.NormalizeName(command.Name);
        var name = normalizedName.Value.Value;
        for (var attempt = 0; attempt < MaximumConflictRetries; attempt++)
        {
            var requestHash = CreateRequestHash(command, name);
            var read = await _store.ReadAsync(
                new AccountOpeningReadRequest(
                    command.Actor.ActorId,
                    command.EventId,
                    name,
                    command.OperationKey.ToString("D", CultureInfo.InvariantCulture)),
                cancellationToken).ConfigureAwait(false);

            if (read.Status == AccountOpeningReadStatus.NameClaimHashCollision)
            {
                return AccountOpeningResult.Unknown(AccountOpeningErrorCode.StoreContractViolation);
            }
            if (read.Status != AccountOpeningReadStatus.Succeeded || read.Snapshot is null)
            {
                return AccountOpeningResult.Unknown(AccountOpeningErrorCode.ReadUnavailable);
            }

            var snapshot = read.Snapshot;
            if (!IsAuthorized(snapshot, command))
            {
                return AccountOpeningResult.Rejected(AccountOpeningErrorCode.Forbidden);
            }

            var existing = ResolveExisting(snapshot.Operation, requestHash);
            if (existing is not null)
            {
                return existing;
            }

            var preparation = Prepare(snapshot, command, name);
            var commit = BuildCommit(command, requestHash, snapshot, preparation);
            var commitResult = await _store.CommitAsync(commit, cancellationToken).ConfigureAwait(false);

            switch (commitResult.Status)
            {
                case AccountOpeningCommitStatus.Committed:
                    return ResolveCommitted(commitResult.Decision, requestHash);
                case AccountOpeningCommitStatus.ConditionFailed:
                    continue;
                case AccountOpeningCommitStatus.FailedBeforeCommit:
                case AccountOpeningCommitStatus.OutcomeUnknown:
                    return await ResolveOutcomeAsync(command, name, requestHash, cancellationToken).ConfigureAwait(false);
                case AccountOpeningCommitStatus.NameClaimHashCollision:
                    return AccountOpeningResult.Unknown(AccountOpeningErrorCode.StoreContractViolation);
                default:
                    return AccountOpeningResult.Unknown(AccountOpeningErrorCode.StoreContractViolation);
            }
        }

        return AccountOpeningResult.Unknown(AccountOpeningErrorCode.ConcurrencyFailure);
    }

    private static AccountOpeningErrorCode? ValidateInput(OpenAccountCommand command)
    {
        if (command.Actor is null || string.IsNullOrWhiteSpace(command.Actor.ActorId) ||
            command.OperationKey == Guid.Empty || string.IsNullOrWhiteSpace(command.EventId) ||
            !IdentifierCalculator.NormalizeName(command.Name).IsSuccess)
        {
            return AccountOpeningErrorCode.InvalidInput;
        }

        if (command.Kind is not (AccountKind.Person or AccountKind.Business))
        {
            return AccountOpeningErrorCode.WrongAccountKind;
        }

        if (command.Kind == AccountKind.Business && command.BankRole)
        {
            return AccountOpeningErrorCode.BankRoleNotAllowed;
        }

        return command.Actor switch
        {
            AccountOpeningActor.Admin => null,
            AccountOpeningActor.BankEmployee employee when string.IsNullOrWhiteSpace(employee.AccountNumber) ||
                string.IsNullOrWhiteSpace(employee.EventId) => AccountOpeningErrorCode.InvalidInput,
            AccountOpeningActor.BankEmployee => null,
            _ => AccountOpeningErrorCode.InvalidInput
        };
    }

    private static bool IsAuthorized(AccountOpeningSnapshot snapshot, OpenAccountCommand command)
    {
        if (command.Actor is AccountOpeningActor.Admin)
        {
            return true;
        }

        return command.Actor is AccountOpeningActor.BankEmployee employee &&
            employee.EventId.Equals(command.EventId, StringComparison.Ordinal) &&
            snapshot.Actor.Exists &&
            command.EventId.Equals(snapshot.Actor.EventId, StringComparison.Ordinal) &&
            employee.AccountNumber.Equals(snapshot.Actor.AccountNumber, StringComparison.Ordinal) &&
            snapshot.Actor.IsAuthorizedBankEmployee;
    }

    private static Preparation Prepare(
        AccountOpeningSnapshot snapshot,
        OpenAccountCommand command,
        string normalizedName)
    {
        if (!snapshot.Event.Exists || snapshot.Event.Code is null)
        {
            return Preparation.Reject(AccountOpeningErrorCode.EventNotFound);
        }

        var existingNames = snapshot.NameClaimExists
            ? new[] { new ExistingAccountName(snapshot.Event.Code, normalizedName) }
            : Array.Empty<ExistingAccountName>();

        var opening = AccountOpeningCalculator.Open(
            snapshot.Counter.NextAccountNumber,
            command.Kind,
            snapshot.Event.Code,
            normalizedName,
            command.BankRole,
            existingNames);

        if (!opening.IsSuccess)
        {
            var error = opening.Error!.Code switch
            {
                DomainErrorCode.DuplicateName => AccountOpeningErrorCode.DuplicateName,
                DomainErrorCode.AccountNumbersExhausted => AccountOpeningErrorCode.AccountNumbersExhausted,
                DomainErrorCode.BankRoleNotAllowed => AccountOpeningErrorCode.BankRoleNotAllowed,
                DomainErrorCode.WrongAccountKind => AccountOpeningErrorCode.WrongAccountKind,
                _ => AccountOpeningErrorCode.InvalidInput
            };
            return Preparation.Reject(error);
        }

        var changes = opening.Value;
        return Preparation.Open(new AccountOpeningMutation(
            changes.NextAccountNumber,
            changes.Account,
            changes.OpeningHistory,
            normalizedName));
    }

    private static AccountOpeningCommit BuildCommit(
        OpenAccountCommand command,
        string requestHash,
        AccountOpeningSnapshot snapshot,
        Preparation preparation)
    {
        var expectedActor = command.Actor is AccountOpeningActor.BankEmployee
            ? new AccountOpeningExpectedActor(
                command.Actor.ActorId,
                snapshot.Actor.Exists,
                snapshot.Actor.EventId,
                snapshot.Actor.AccountNumber,
                snapshot.Actor.IsAuthorizedBankEmployee,
                snapshot.Actor.Version)
            : null;

        return new AccountOpeningCommit(
            new AccountOpeningStoreOperation(
                command.Actor.ActorId,
                command.OperationKey.ToString("D", CultureInfo.InvariantCulture),
                requestHash),
            new AccountOpeningExpectedEvent(command.EventId, snapshot.Event.Exists),
            expectedActor,
            preparation.Mutation is null
                ? null
                : new AccountOpeningOpeningConditions(
                    snapshot.Counter.Version,
                    snapshot.Counter.NextAccountNumber,
                    NameClaimMustBeAbsent: true),
            preparation.Mutation,
            preparation.Error);
    }

    private static AccountOpeningResult? ResolveExisting(
        AccountOpeningStoredDecision? operation,
        string requestHash)
    {
        if (operation is null)
        {
            return null;
        }

        if (!string.Equals(operation.RequestHash, requestHash, StringComparison.Ordinal))
        {
            return AccountOpeningResult.Rejected(AccountOpeningErrorCode.IdempotencyConflict);
        }

        return operation.Kind switch
        {
            AccountOpeningStoredDecisionKind.Succeeded when operation.Account is not null =>
                AccountOpeningResult.Opened(operation.Account, replayed: true),
            AccountOpeningStoredDecisionKind.Rejected when operation.Error is not null =>
                AccountOpeningResult.Rejected(operation.Error.Value, replayed: true),
            _ => AccountOpeningResult.Unknown(AccountOpeningErrorCode.StoreContractViolation)
        };
    }

    private static AccountOpeningResult ResolveCommitted(
        AccountOpeningStoredDecision? decision,
        string requestHash)
    {
        var result = ResolveExisting(decision, requestHash)
            ?? AccountOpeningResult.Unknown(AccountOpeningErrorCode.StoreContractViolation);

        if (!result.Replayed)
        {
            return result;
        }

        return result.Kind == AccountOpeningResultKind.Opened
            ? AccountOpeningResult.Opened(result.Account!)
            : AccountOpeningResult.Rejected(result.Error!.Value);
    }

    private async Task<AccountOpeningResult> ResolveOutcomeAsync(
        OpenAccountCommand command,
        string normalizedName,
        string requestHash,
        CancellationToken cancellationToken)
    {
        var read = await _store.ReadAsync(
            new AccountOpeningReadRequest(
                command.Actor.ActorId,
                command.EventId,
                normalizedName,
                command.OperationKey.ToString("D", CultureInfo.InvariantCulture)),
            cancellationToken).ConfigureAwait(false);

        if (read.Status == AccountOpeningReadStatus.NameClaimHashCollision)
        {
            return AccountOpeningResult.Unknown(AccountOpeningErrorCode.StoreContractViolation);
        }
        if (read.Status != AccountOpeningReadStatus.Succeeded || read.Snapshot is null)
        {
            return AccountOpeningResult.Unknown(AccountOpeningErrorCode.CommitOutcomeUnknown);
        }

        if (!IsAuthorized(read.Snapshot, command))
        {
            return AccountOpeningResult.Rejected(AccountOpeningErrorCode.Forbidden);
        }

        return ResolveExisting(read.Snapshot.Operation, requestHash)
            ?? AccountOpeningResult.Unknown(AccountOpeningErrorCode.CommitOutcomeUnknown);
    }

    private static string CreateRequestHash(OpenAccountCommand command, string normalizedName)
    {
        var values = new[]
        {
            "account-opening-v1",
            command.Actor.ActorId,
            command.EventId,
            command.Kind.ToString(),
            normalizedName,
            command.BankRole ? "true" : "false"
        };
        var bytes = Encoding.UTF8.GetBytes(string.Concat(values.Select(value => $"{Encoding.UTF8.GetByteCount(value)}:{value}")));
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private sealed record Preparation(AccountOpeningMutation? Mutation,        AccountOpeningErrorCode? Error)
    {
        public static Preparation Open(AccountOpeningMutation mutation) => new(mutation, null);
        public static Preparation Reject(AccountOpeningErrorCode error) => new(null, error);
    }
}
