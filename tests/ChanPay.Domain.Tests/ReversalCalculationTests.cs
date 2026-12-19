using System.Numerics;

namespace ChanPay.Domain.Tests;

[TestClass]
public sealed class ReversalCalculationTests
{
    [TestMethod]
    [DataRow(TransactionKind.Payment, 0, 0)]
    [DataRow(TransactionKind.Payment, 30, 30)]
    [DataRow(TransactionKind.Payment, 100, 100)]
    [DataRow(TransactionKind.Payment, 150, 100)]
    [DataRow(TransactionKind.Salary, 0, 0)]
    [DataRow(TransactionKind.Salary, 30, 30)]
    [DataRow(TransactionKind.Salary, 100, 100)]
    [DataRow(TransactionKind.Salary, 150, 100)]
    public void Reversal_debits_available_recipient_balance_and_refunds_full_amount(
        TransactionKind kind,
        int recipientBalance,
        int expectedDebit)
    {
        var payer = kind == TransactionKind.Payment ? Person("101", 0) : Business("101", 0);
        var recipient = kind == TransactionKind.Payment ? Business("102", recipientBalance) : Person("102", recipientBalance);
        var original = Original(kind, payer.Reference, recipient.Reference, isReversed: false);

        var result = TransactionCalculator.Reverse(original, payer, recipient);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(new BigInteger(expectedDebit), result.Value.DebitedFromRecipient);
        Assert.AreEqual(new BigInteger(100), result.Value.RefundedAmount.Value);
        Assert.AreEqual(new BigInteger(100), result.Value.OriginalPayer.Balance);
        Assert.AreEqual(new BigInteger(recipientBalance - expectedDebit), result.Value.OriginalRecipient.Balance);
        Assert.AreEqual(BigInteger.Zero, payer.Balance);
        Assert.AreEqual(new BigInteger(recipientBalance), recipient.Balance);
    }

    [TestMethod]
    [DataRow(TransactionKind.Opening)]
    [DataRow(TransactionKind.Deposit)]
    [DataRow(TransactionKind.Withdrawal)]
    [DataRow(TransactionKind.Reversal)]
    public void Reversal_rejects_kinds_other_than_payment_and_salary(TransactionKind kind)
    {
        var payer = Person("101", 0);
        var recipient = Business("102", 30);

        var result = TransactionCalculator.Reverse(
            Original(kind, payer.Reference, recipient.Reference, isReversed: false),
            payer,
            recipient);

        Assert.AreEqual(DomainErrorCode.ReversalNotAllowed, result.Error!.Code);
    }

    [TestMethod]
    public void Reversal_rejects_an_already_reversed_transaction()
    {
        var payer = Person("101", 0);
        var recipient = Business("102", 100);

        var result = TransactionCalculator.Reverse(
            Original(TransactionKind.Payment, payer.Reference, recipient.Reference, isReversed: true),
            payer,
            recipient);

        Assert.AreEqual(DomainErrorCode.AlreadyReversed, result.Error!.Code);
        Assert.AreEqual(BigInteger.Zero, payer.Balance);
        Assert.AreEqual(new BigInteger(100), recipient.Balance);
    }

    [TestMethod]
    public void Reversal_rejects_accounts_different_from_the_original_transaction()
    {
        var payer = Person("101", 0);
        var recipient = Business("102", 100);
        var otherRecipient = Business("103", 100);
        var original = Original(TransactionKind.Payment, payer.Reference, recipient.Reference);

        var result = TransactionCalculator.Reverse(original, payer, otherRecipient);

        Assert.AreEqual(DomainErrorCode.AccountMismatch, result.Error!.Code);
    }

    [TestMethod]
    public void Reversal_rejects_account_kinds_inconsistent_with_payment()
    {
        var payer = Business("101", 0);
        var recipient = Person("102", 100);
        var original = Original(TransactionKind.Payment, payer.Reference, recipient.Reference);

        var result = TransactionCalculator.Reverse(original, payer, recipient);

        Assert.AreEqual(DomainErrorCode.WrongAccountKind, result.Error!.Code);
    }

    private static OriginalTransaction Original(
        TransactionKind kind,
        AccountReference payer,
        AccountReference recipient,
        bool isReversed = false)
    {
        Assert.IsTrue(PointAmount.TryParse("100", out var amount));
        return new OriginalTransaction("transaction", kind, "event", payer, recipient, amount, isReversed);
    }

    private static AccountState Person(string number, int balance) =>
        new("event", number, AccountKind.Person, balance);

    private static AccountState Business(string number, int balance) =>
        new("event", number, AccountKind.Business, balance);
}
