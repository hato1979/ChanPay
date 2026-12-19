using ChanPay.Domain;

namespace ChanPay.Application;

public abstract record TransactionApplicationActor(string ActorId)
{
    public sealed record Admin(string Id) : TransactionApplicationActor(Id);
    public sealed record Store(string Id, string EventId, string BusinessAccountNumber) : TransactionApplicationActor(Id);
    public sealed record BankEmployee(string Id, string EventId, string AccountNumber) : TransactionApplicationActor(Id);
}

public abstract record TransactionApplicationCommand(
    TransactionApplicationActor Actor,
    Guid OperationKey,
    string EventId,
    string? Amount);

public sealed record PaymentTransactionCommand(
    TransactionApplicationActor StoreActor,
    Guid OperationKey,
    string EventId,
    string PayerAccountNumber,
    string? Amount) : TransactionApplicationCommand(StoreActor, OperationKey, EventId, Amount);

public sealed record SalaryTransactionCommand(
    TransactionApplicationActor StoreActor,
    Guid OperationKey,
    string EventId,
    string RecipientAccountNumber,
    string? Amount) : TransactionApplicationCommand(StoreActor, OperationKey, EventId, Amount);

public sealed record DepositTransactionCommand(
    TransactionApplicationActor BankActor,
    Guid OperationKey,
    string EventId,
    string AccountNumber,
    string? Amount) : TransactionApplicationCommand(BankActor, OperationKey, EventId, Amount);

public sealed record WithdrawalTransactionCommand(
    TransactionApplicationActor BankActor,
    Guid OperationKey,
    string EventId,
    string AccountNumber,
    string? Amount) : TransactionApplicationCommand(BankActor, OperationKey, EventId, Amount);

public sealed record ReversalTransactionCommand(
    TransactionApplicationActor BankActor,
    Guid OperationKey,
    string EventId,
    string OriginalTransactionId) : TransactionApplicationCommand(BankActor, OperationKey, EventId, null);

public enum TransactionApplicationResultKind
{
    Succeeded,
    Rejected,
    OutcomeUnknown
}

public enum TransactionApplicationErrorCode
{
    InvalidInput,
    Forbidden,
    EventMismatch,
    AccountNotFound,
    OriginalTransactionNotFound,
    WrongAccountKind,
    InvalidAmount,
    InsufficientFunds,
    ReversalNotAllowed,
    AlreadyReversed,
    AccountMismatch,
    IdempotencyConflict,
    ReadUnavailable,
    TemporaryFailure,
    CommitOutcomeUnknown,
    ConcurrencyFailure,
    StoreContractViolation
}

public sealed record TransactionApplicationResult
{
    private TransactionApplicationResult(
        TransactionApplicationResultKind kind,
        string? transactionId,
        TransactionApplicationErrorCode? error,
        bool replayed)
    {
        Kind = kind;
        TransactionId = transactionId;
        Error = error;
        Replayed = replayed;
    }

    public TransactionApplicationResultKind Kind { get; }
    public string? TransactionId { get; }
    public TransactionApplicationErrorCode? Error { get; }
    public bool Replayed { get; }

    public static TransactionApplicationResult Succeeded(string transactionId, bool replayed = false) =>
        new(TransactionApplicationResultKind.Succeeded, transactionId, null, replayed);

    public static TransactionApplicationResult Rejected(
        TransactionApplicationErrorCode error,
        bool replayed = false) =>
        new(TransactionApplicationResultKind.Rejected, null, error, replayed);

    public static TransactionApplicationResult Unknown(TransactionApplicationErrorCode error) =>
        new(TransactionApplicationResultKind.OutcomeUnknown, null, error, false);
}

public sealed record TransactionApplicationHistoryEntry(
    string Id,
    string EventId,
    TransactionKind Kind,
    DateTimeOffset OccurredAt,
    PointAmount Amount,
    AccountReference? Payer,
    AccountReference? Recipient,
    string? OriginalTransactionId,
    System.Numerics.BigInteger? DebitedFromOriginalRecipient);

public sealed record TransactionApplicationStoreAccount(AccountState State, string Version);

public sealed record TransactionApplicationStoreTransaction(
    OriginalTransaction Transaction,
    string Version);

public enum TransactionApplicationActorPermission
{
    Store,
    AuthorizedBankEmployee,
    Other
}

public sealed record TransactionApplicationStoreActor(
    bool Exists,
    string? EventId,
    string? AccountNumber,
    TransactionApplicationActorPermission Permission,
    string? Version);

public enum TransactionApplicationStoredDecisionKind
{
    Succeeded,
    Rejected
}

public sealed record TransactionApplicationStoredDecision(
    string RequestHash,
    TransactionApplicationStoredDecisionKind Kind,
    string? TransactionId,
    TransactionApplicationErrorCode? Error);
