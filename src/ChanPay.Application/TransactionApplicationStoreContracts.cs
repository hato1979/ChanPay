using ChanPay.Domain;

namespace ChanPay.Application;

public enum TransactionApplicationReadStatus
{
    Succeeded,
    TemporaryFailure
}

public enum TransactionApplicationCommitStatus
{
    Committed,
    ConditionFailed,
    FailedBeforeCommit,
    OutcomeUnknown
}

public sealed record TransactionApplicationReadRequest(
    string ActorId,
    string OperationKey,
    string EventId,
    IReadOnlyList<string> AccountNumbers,
    string? OriginalTransactionId);

public sealed record TransactionApplicationSnapshot(
    TransactionApplicationStoreActor Actor,
    IReadOnlyList<TransactionApplicationStoreAccount> Accounts,
    TransactionApplicationStoreTransaction? OriginalTransaction,
    bool OriginalTransactionExists,
    TransactionApplicationStoredDecision? Operation);

public sealed record TransactionApplicationReadResult(
    TransactionApplicationReadStatus Status,
    TransactionApplicationSnapshot? Snapshot);

public sealed record TransactionApplicationStoreOperation(
    string ActorId,
    string OperationKey,
    string RequestHash);

public sealed record TransactionApplicationExpectedAccount(
    string EventId,
    string AccountNumber,
    bool MustExist,
    string? Version);

public sealed record TransactionApplicationExpectedTransaction(
    string TransactionId,
    bool MustExist,
    string? Version);

public sealed record TransactionApplicationExpectedActor(
    string ActorId,
    bool MustExist,
    string? EventId,
    string? AccountNumber,
    TransactionApplicationActorPermission Permission,
    string? Version);

public sealed record TransactionApplicationMutation(
    IReadOnlyList<AccountState> ReplacementAccounts,
    TransactionApplicationHistoryEntry History,
    OriginalTransaction? ReversedOriginal,
    string? ReversedOriginalVersion);

public sealed record TransactionApplicationCommit(
    TransactionApplicationStoreOperation Operation,
    TransactionApplicationExpectedActor? Actor,
    IReadOnlyList<TransactionApplicationExpectedAccount> Accounts,
    TransactionApplicationExpectedTransaction? OriginalTransaction,
    TransactionApplicationMutation? Mutation,
    TransactionApplicationErrorCode? Rejection);

public sealed record TransactionApplicationCommitResult(
    TransactionApplicationCommitStatus Status,
    TransactionApplicationStoredDecision? Decision);

/// <summary>
/// Persistence boundary for transaction processing. This is a conditional, all-or-nothing contract,
/// not an implementation and not a best-effort store.
/// </summary>
public interface ITransactionApplicationStore
{
    /// <summary>
    /// Reads the latest actor state, requested accounts, the original transaction and any
    /// accounts referenced by it, plus the settled operation result for the actor and key.
    /// </summary>
    Task<TransactionApplicationReadResult> ReadAsync(
        TransactionApplicationReadRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically validates every actor/account/transaction version and event/account identity, then
    /// replaces all accounts, writes the history, updates reversal state and stores the operation result.
    /// The stored operation must include the original endpoint's HTTP status and JSON response body,
    /// including the balance at commit time where applicable, for <see cref="IOperationQueryStore"/>.
    /// A success must commit those items together; a rejection must only settle the operation. Nothing
    /// may commit on ConditionFailed or FailedBeforeCommit. An ambiguous network/commit outcome must
    /// return OutcomeUnknown and must not be converted to a definite rejection.
    /// </summary>
    /// <remarks>
    /// The duplicate-key operation record is permanent and keyed by actor plus operation key. A retry
    /// with the same request hash is a replay; a different hash conflicts. Before returning any existing
    /// settled result, the implementation must validate all supplied actor, account and transaction
    /// conditions, including the actor's latest bank/store permission. Account conditions explicitly
    /// cover each distinct source, recipient and actor account, while reversal additionally conditions
    /// the original transaction. A production implementation must coalesce duplicate expectations when
    /// an actor and mutated account refer to the same persisted document.
    /// </remarks>
    Task<TransactionApplicationCommitResult> CommitAsync(
        TransactionApplicationCommit commit,
        CancellationToken cancellationToken = default);
}
