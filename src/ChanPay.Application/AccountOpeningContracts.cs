using ChanPay.Domain;

namespace ChanPay.Application;

public abstract record AccountOpeningActor(string ActorId)
{
    public sealed record Admin(string Id) : AccountOpeningActor(Id);
    public sealed record BankEmployee(string Id, string EventId, string AccountNumber) : AccountOpeningActor(Id);
}

public sealed record OpenAccountCommand(
    AccountOpeningActor Actor,
    Guid OperationKey,
    string EventId,
    AccountKind Kind,
    string Name,
    bool BankRole);

public enum AccountOpeningResultKind
{
    Opened,
    Rejected,
    OutcomeUnknown
}

public enum AccountOpeningErrorCode
{
    InvalidInput,
    WrongAccountKind,
    BankRoleNotAllowed,
    Forbidden,
    EventNotFound,
    DuplicateName,
    AccountNumbersExhausted,
    IdempotencyConflict,
    ReadUnavailable,
    TemporaryFailure,
    CommitOutcomeUnknown,
    ConcurrencyFailure,
    StoreContractViolation
}

public sealed record AccountOpeningResult
{
    private AccountOpeningResult(
        AccountOpeningResultKind kind,
        OpenedAccount? account,
        AccountOpeningErrorCode? error,
        bool replayed)
    {
        Kind = kind;
        Account = account;
        Error = error;
        Replayed = replayed;
    }

    public AccountOpeningResultKind Kind { get; }
    public OpenedAccount? Account { get; }
    public AccountOpeningErrorCode? Error { get; }
    public bool Replayed { get; }

    public static AccountOpeningResult Opened(OpenedAccount account, bool replayed = false) =>
        new(AccountOpeningResultKind.Opened, account, null, replayed);

    public static AccountOpeningResult Rejected(AccountOpeningErrorCode error, bool replayed = false) =>
        new(AccountOpeningResultKind.Rejected, null, error, replayed);

    public static AccountOpeningResult Unknown(AccountOpeningErrorCode error) =>
        new(AccountOpeningResultKind.OutcomeUnknown, null, error, false);
}
