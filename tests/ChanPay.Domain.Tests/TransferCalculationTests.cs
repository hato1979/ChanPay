using System.Numerics;

namespace ChanPay.Domain.Tests;

[TestClass]
public sealed class TransferCalculationTests
{
    [TestMethod]
    public void Payment_moves_equal_amount_from_person_to_business_without_mutation()
    {
        var payer = Person("101", 100);
        var recipient = Business("102", 50);

        var result = TransactionCalculator.Payment(payer, recipient, "100");

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(BigInteger.Zero, result.Value.Payer.Balance);
        Assert.AreEqual(new BigInteger(150), result.Value.Recipient.Balance);
        Assert.AreEqual(new BigInteger(100), payer.Balance);
        Assert.AreEqual(new BigInteger(50), recipient.Balance);
    }

    [TestMethod]
    public void Salary_moves_amount_from_business_to_person()
    {
        var result = TransactionCalculator.Salary(Business("101", 150), Person("102", 0), "150");

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(BigInteger.Zero, result.Value.Payer.Balance);
        Assert.AreEqual(new BigInteger(150), result.Value.Recipient.Balance);
    }

    [TestMethod]
    [DataRow("payment")]
    [DataRow("salary")]
    public void Transfer_rejects_insufficient_funds(string operation)
    {
        var payer = operation == "payment" ? Person("101", 99) : Business("101", 99);
        var recipient = operation == "payment" ? Business("102", 0) : Person("102", 0);

        var result = operation == "payment"
            ? TransactionCalculator.Payment(payer, recipient, "100")
            : TransactionCalculator.Salary(payer, recipient, "100");

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(DomainErrorCode.InsufficientFunds, result.Error!.Code);
        Assert.AreEqual(new BigInteger(99), payer.Balance);
        Assert.AreEqual(BigInteger.Zero, recipient.Balance);
    }

    [TestMethod]
    public void Transfer_rejects_different_events()
    {
        var payer = Person("101", 100, "event-a");
        var recipient = Business("102", 0, "event-b");

        var result = TransactionCalculator.Payment(payer, recipient, "30");

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(DomainErrorCode.EventMismatch, result.Error!.Code);
    }

    [TestMethod]
    public void Payment_and_salary_require_their_account_kinds()
    {
        var invalidPayment = TransactionCalculator.Payment(Person("101", 100), Person("102", 0), "30");
        var invalidSalary = TransactionCalculator.Salary(Business("101", 100), Business("102", 0), "30");

        Assert.AreEqual(DomainErrorCode.WrongAccountKind, invalidPayment.Error!.Code);
        Assert.AreEqual(DomainErrorCode.WrongAccountKind, invalidSalary.Error!.Code);
    }

    [TestMethod]
    public void Arbitrary_precision_transfer_is_supported()
    {
        var digits = new string('9', 500);
        var huge = BigInteger.Parse(digits);

        var result = TransactionCalculator.Payment(Person("101", huge), Business("102", 0), digits);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(BigInteger.Zero, result.Value.Payer.Balance);
        Assert.AreEqual(huge, result.Value.Recipient.Balance);
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("01")]
    [DataRow("-1")]
    [DataRow("1.5")]
    [DataRow("1e2")]
    [DataRow(" 100")]
    public void Transfer_rejects_invalid_amounts(string amount)
    {
        var result = TransactionCalculator.Payment(Person("101", 100), Business("102", 0), amount);

        Assert.AreEqual(DomainErrorCode.InvalidAmount, result.Error!.Code);
    }

    private static AccountState Person(string number, BigInteger balance, string eventId = "event") =>
        new(eventId, number, AccountKind.Person, balance);

    private static AccountState Business(string number, BigInteger balance, string eventId = "event") =>
        new(eventId, number, AccountKind.Business, balance);
}
