using System.Numerics;

namespace ChanPay.Domain;

public static class TransactionCalculator
{
    public static DomainResult<TransferChanges> Payment(
        AccountState payer,
        AccountState recipient,
        string? amount) => Transfer(TransactionKind.Payment, payer, recipient, amount);

    public static DomainResult<TransferChanges> Salary(
        AccountState payer,
        AccountState recipient,
        string? amount) => Transfer(TransactionKind.Salary, payer, recipient, amount);

    public static DomainResult<CashOperationChanges> Deposit(AccountState account, string? amount) =>
        CashOperation(account, amount, isWithdrawal: false);

    public static DomainResult<CashOperationChanges> Withdrawal(AccountState account, string? amount) =>
        CashOperation(account, amount, isWithdrawal: true);

    public static DomainResult<ReversalChanges> Reverse(
        OriginalTransaction original,
        AccountState originalPayer,
        AccountState originalRecipient)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(originalPayer);
        ArgumentNullException.ThrowIfNull(originalRecipient);

        if (original.Kind is not (TransactionKind.Payment or TransactionKind.Salary))
        {
            return DomainResult<ReversalChanges>.Failure(DomainErrorCode.ReversalNotAllowed);
        }

        if (original.IsReversed)
        {
            return DomainResult<ReversalChanges>.Failure(DomainErrorCode.AlreadyReversed);
        }

        if (original.Payer is null ||
            original.Recipient is null ||
            originalPayer.Reference != original.Payer ||
            originalRecipient.Reference != original.Recipient ||
            originalPayer.EventId != original.EventId ||
            originalRecipient.EventId != original.EventId)
        {
            return DomainResult<ReversalChanges>.Failure(DomainErrorCode.AccountMismatch);
        }

        if (!HasRequiredKinds(original.Kind, originalPayer.Kind, originalRecipient.Kind))
        {
            return DomainResult<ReversalChanges>.Failure(DomainErrorCode.WrongAccountKind);
        }

        var debit = BigInteger.Min(original.Amount.Value, originalRecipient.Balance);
        var changes = new ReversalChanges(
            originalPayer.WithBalance(originalPayer.Balance + original.Amount.Value),
            originalRecipient.WithBalance(originalRecipient.Balance - debit),
            original.Amount,
            debit);

        return DomainResult<ReversalChanges>.Success(changes);
    }

    private static DomainResult<TransferChanges> Transfer(
        TransactionKind kind,
        AccountState payer,
        AccountState recipient,
        string? text)
    {
        ArgumentNullException.ThrowIfNull(payer);
        ArgumentNullException.ThrowIfNull(recipient);

        if (!PointAmount.TryParse(text, out var amount))
        {
            return DomainResult<TransferChanges>.Failure(DomainErrorCode.InvalidAmount);
        }

        if (payer.EventId != recipient.EventId)
        {
            return DomainResult<TransferChanges>.Failure(DomainErrorCode.EventMismatch);
        }

        if (!HasRequiredKinds(kind, payer.Kind, recipient.Kind))
        {
            return DomainResult<TransferChanges>.Failure(DomainErrorCode.WrongAccountKind);
        }

        if (payer.Balance < amount.Value)
        {
            return DomainResult<TransferChanges>.Failure(DomainErrorCode.InsufficientFunds);
        }

        var changes = new TransferChanges(
            payer.WithBalance(payer.Balance - amount.Value),
            recipient.WithBalance(recipient.Balance + amount.Value),
            amount);

        return DomainResult<TransferChanges>.Success(changes);
    }

    private static DomainResult<CashOperationChanges> CashOperation(
        AccountState account,
        string? text,
        bool isWithdrawal)
    {
        ArgumentNullException.ThrowIfNull(account);

        if (!PointAmount.TryParse(text, out var amount))
        {
            return DomainResult<CashOperationChanges>.Failure(DomainErrorCode.InvalidAmount);
        }

        if (isWithdrawal && account.Balance < amount.Value)
        {
            return DomainResult<CashOperationChanges>.Failure(DomainErrorCode.InsufficientFunds);
        }

        var balance = isWithdrawal
            ? account.Balance - amount.Value
            : account.Balance + amount.Value;

        return DomainResult<CashOperationChanges>.Success(
            new CashOperationChanges(account.WithBalance(balance), amount));
    }

    private static bool HasRequiredKinds(TransactionKind kind, AccountKind payer, AccountKind recipient) =>
        kind == TransactionKind.Payment
            ? payer == AccountKind.Person && recipient == AccountKind.Business
            : kind == TransactionKind.Salary && payer == AccountKind.Business && recipient == AccountKind.Person;
}
