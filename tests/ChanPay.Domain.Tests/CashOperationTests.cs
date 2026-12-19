using System.Numerics;

namespace ChanPay.Domain.Tests;

[TestClass]
public sealed class CashOperationTests
{
    [TestMethod]
    public void Deposit_adds_the_amount()
    {
        var account = new AccountState("event", "101", AccountKind.Person, 30);

        var result = TransactionCalculator.Deposit(account, "100");

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(new BigInteger(130), result.Value.Account.Balance);
        Assert.AreEqual(new BigInteger(30), account.Balance);
    }

    [TestMethod]
    public void Withdrawal_accepts_exact_balance()
    {
        var result = TransactionCalculator.Withdrawal(
            new AccountState("event", "101", AccountKind.Business, 100),
            "100");

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(BigInteger.Zero, result.Value.Account.Balance);
    }

    [TestMethod]
    public void Withdrawal_rejects_insufficient_funds()
    {
        var account = new AccountState("event", "101", AccountKind.Person, 99);

        var result = TransactionCalculator.Withdrawal(account, "100");

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(DomainErrorCode.InsufficientFunds, result.Error!.Code);
        Assert.AreEqual(new BigInteger(99), account.Balance);
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("-30")]
    [DataRow("1.0")]
    [DataRow("030")]
    public void Cash_operations_reject_invalid_amounts(string amount)
    {
        var account = new AccountState("event", "101", AccountKind.Person, 100);

        Assert.AreEqual(DomainErrorCode.InvalidAmount, TransactionCalculator.Deposit(account, amount).Error!.Code);
        Assert.AreEqual(DomainErrorCode.InvalidAmount, TransactionCalculator.Withdrawal(account, amount).Error!.Code);
    }
}
