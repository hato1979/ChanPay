using ChanPay.Domain;

namespace ChanPay.Application;

public enum AccountOpeningReadStatus
{
    Succeeded,
    TemporaryFailure,
    NameClaimHashCollision
}

public enum AccountOpeningCommitStatus
{
    Committed,
    ConditionFailed,
    FailedBeforeCommit,
    NameClaimHashCollision,
    OutcomeUnknown
}

public sealed record AccountOpeningReadRequest(
    string ActorId,
    string EventId,
    string NormalizedName,
    string OperationKey);

public sealed record AccountOpeningStoreEvent(bool Exists, string? Code);

public sealed record AccountOpeningStoreActor(
    bool Exists,
    string? EventId,
    string? AccountNumber,
    bool IsAuthorizedBankEmployee,
    string? Version);

public sealed record AccountOpeningCounter(int NextAccountNumber, string Version);

public enum AccountOpeningStoredDecisionKind
{
    Succeeded,
    Rejected
}

public sealed record AccountOpeningStoredDecision(
    string RequestHash,
    AccountOpeningStoredDecisionKind Kind,
    OpenedAccount? Account,
    AccountOpeningErrorCode? Error);

public sealed record AccountOpeningSnapshot(
    AccountOpeningStoreEvent Event,
    AccountOpeningStoreActor Actor,
    AccountOpeningCounter Counter,
    bool NameClaimExists,
    AccountOpeningStoredDecision? Operation);

public sealed record AccountOpeningReadResult(
    AccountOpeningReadStatus Status,
    AccountOpeningSnapshot? Snapshot);

public sealed record AccountOpeningStoreOperation(
    string ActorId,
    string OperationKey,
    string RequestHash);

public sealed record AccountOpeningMutation(
    int NextCounterValue,
    OpenedAccount Account,
    OpeningHistoryEntry OpeningHistory,
    string NameClaimValue);

public sealed record AccountOpeningExpectedEvent(string EventId, bool Exists);

public sealed record AccountOpeningExpectedActor(
    string ActorId,
    bool Exists,
    string? EventId,
    string? AccountNumber,
    bool IsAuthorizedBankEmployee,
    string? Version);

public sealed record AccountOpeningOpeningConditions(
    string CounterVersion,
    int ExpectedNextAccountNumber,
    bool NameClaimMustBeAbsent);

public sealed record AccountOpeningCommit(
    AccountOpeningStoreOperation Operation,
    AccountOpeningExpectedEvent Event,
    AccountOpeningExpectedActor? Actor,
    AccountOpeningOpeningConditions? OpeningConditions,
    AccountOpeningMutation? Mutation,
    AccountOpeningErrorCode? Rejection);

public sealed record AccountOpeningCommitResult(
    AccountOpeningCommitStatus Status,
    AccountOpeningStoredDecision? Decision);

/// <summary>
/// Persistence contract for account opening. Implementations must not be partial stores and may not
/// treat best-effort retries as success.
/// </summary>
public interface IAccountOpeningStore
{
    /// <summary>
    /// Reads the current event, actor, counter, name claim and settled operation result.
    /// A claim read must compare the persisted event ID and normalized name with the request;
    /// an unequal pair is reported as <see cref="AccountOpeningReadStatus.NameClaimHashCollision"/>.
    /// </summary>
    Task<AccountOpeningReadResult> ReadAsync(
        AccountOpeningReadRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically commits every item below in one transaction:
    /// <list type="bullet">
    /// <item>the operation result for actor + operation key, only once and with request-hash conflict protection;</item>
    /// <item>counter conditional replacement;</item>
    /// <item>creation of the event-wide name claim;</item>
    /// <item>account and opening-history creation;</item>
    /// <item>the expected event existence and, for a bank employee, the actor version and bank permission.</item>
    /// </list>
    /// The operation must include the original endpoint's HTTP status and JSON response body for
    /// <see cref="IOperationQueryStore"/>. A rejection has no account mutation but still finalizes the
    /// operation atomically under the supplied event/actor expectations. The name-claim create must use
    /// an ID derived from event ID and normalized name; on an ID collision the store must compare the
    /// persisted event ID and normalized name. An equal
    /// pair is an ordinary claim conflict, while an unequal pair is a hash collision/internal invariant error
    /// reported as <see cref="AccountOpeningCommitStatus.NameClaimHashCollision"/>. <see cref="AccountOpeningCommitStatus.Committed"/>
    /// means the result was durably finalized. <see cref="AccountOpeningCommitStatus.ConditionFailed"/> means
    /// nothing committed. A timeout or ambiguous response must be
    /// <see cref="AccountOpeningCommitStatus.OutcomeUnknown"/>; it must never be reported as committed.
    /// A store is allowed to return a pre-existing settled result when the same actor/key/hash is retried,
    /// but must first validate the supplied event and actor conditions, including current bank permission.
    /// It must never apply account effects twice.
    /// </summary>
    Task<AccountOpeningCommitResult> CommitAsync(
        AccountOpeningCommit commit,
        CancellationToken cancellationToken = default);
}
