using System.Numerics;

namespace ChanPay.Domain;

public enum DomainErrorCode
{
    InvalidAmount,
    InsufficientFunds,
    EventMismatch,
    WrongAccountKind,
    ReversalNotAllowed,
    AlreadyReversed,
    AccountMismatch,
    InvalidEventCode,
    InvalidName,
    InvalidCounter,
    AccountNumbersExhausted,
    DuplicateName,
    InvalidExistingState,
    BankRoleNotAllowed
}

public sealed record DomainError(DomainErrorCode Code);

public sealed class DomainResult<T> where T : class
{
    private readonly T? _value;

    private DomainResult(T? value, DomainError? error)
    {
        _value = value;
        Error = error;
    }

    public bool IsSuccess => Error is null;
    public DomainError? Error { get; }
    public T Value => IsSuccess ? _value! : throw new InvalidOperationException("The calculation failed.");

    public static DomainResult<T> Success(T value) => new(value, null);
    public static DomainResult<T> Failure(DomainErrorCode code) => new(null, new DomainError(code));
}

public sealed record TransferChanges(AccountState Payer, AccountState Recipient, PointAmount Amount);

public sealed record CashOperationChanges(AccountState Account, PointAmount Amount);

public sealed record ReversalChanges(
    AccountState OriginalPayer,
    AccountState OriginalRecipient,
    PointAmount RefundedAmount,
    BigInteger DebitedFromRecipient);
