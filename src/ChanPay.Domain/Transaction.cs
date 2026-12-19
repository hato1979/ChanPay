namespace ChanPay.Domain;

public enum TransactionKind
{
    Opening,
    Payment,
    Salary,
    Deposit,
    Withdrawal,
    Reversal
}

public sealed record OriginalTransaction(
    string Id,
    TransactionKind Kind,
    string EventId,
    AccountReference? Payer,
    AccountReference? Recipient,
    PointAmount Amount,
    bool IsReversed);
