using System.Numerics;

namespace ChanPay.Domain.Tests;

[TestClass]
public sealed class AccountOpeningCalculatorTests
{
    [TestMethod]
    public void Opening_starts_at_101_and_returns_next_counter_account_and_history()
    {
        var result = AccountOpeningCalculator.Open(
            101,
            AccountKind.Person,
            "  event-a  ",
            "  Alice  ",
            bankRole: true,
            []);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(102, result.Value.NextAccountNumber);
        Assert.AreEqual("101", result.Value.Account.Number);
        Assert.AreEqual("event-a", result.Value.Account.EventCode);
        Assert.AreEqual("Alice", result.Value.Account.Name);
        Assert.AreEqual(AccountKind.Person, result.Value.Account.Kind);
        Assert.AreEqual(new BigInteger(3000), result.Value.Account.Balance);
        Assert.IsTrue(result.Value.Account.BankRole);
        Assert.AreEqual(TransactionKind.Opening, result.Value.OpeningHistory.Kind);
        Assert.AreEqual(new BigInteger(3000), result.Value.OpeningHistory.Amount);
        Assert.AreEqual("101", result.Value.OpeningHistory.AccountNumber);
    }

    [TestMethod]
    public void Opening_business_uses_zero_initial_balance_and_false_bank_role()
    {
        var result = AccountOpeningCalculator.Open(120, AccountKind.Business, "event", "Shop", false, []);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(BigInteger.Zero, result.Value.Account.Balance);
        Assert.IsFalse(result.Value.Account.BankRole);
        Assert.AreEqual(BigInteger.Zero, result.Value.OpeningHistory.Amount);
    }

    [TestMethod]
    public void Counter_999_allocates_999_and_then_reports_exhaustion_without_calculated_changes()
    {
        var last = AccountOpeningCalculator.Open(999, AccountKind.Person, "event-a", "Last", false, []);
        var exhausted = AccountOpeningCalculator.Open(1000, AccountKind.Business, "event-b", "Extra", false, []);

        Assert.IsTrue(last.IsSuccess);
        Assert.AreEqual("999", last.Value.Account.Number);
        Assert.AreEqual(1000, last.Value.NextAccountNumber);
        Assert.IsFalse(exhausted.IsSuccess);
        Assert.AreEqual(DomainErrorCode.AccountNumbersExhausted, exhausted.Error!.Code);
    }

    [TestMethod]
    public void Forty_first_account_is_not_restricted()
    {
        var result = AccountOpeningCalculator.Open(141, AccountKind.Person, "event", "Number 41", false, []);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual("141", result.Value.Account.Number);
        Assert.AreEqual(142, result.Value.NextAccountNumber);
    }

    [TestMethod]
    [DataRow(AccountKind.Person, AccountKind.Business)]
    [DataRow(AccountKind.Business, AccountKind.Person)]
    public void Duplicate_name_is_rejected_across_account_kinds_in_same_event(
        AccountKind existingKind,
        AccountKind requestedKind)
    {
        _ = existingKind;
        var existing = new[] { new ExistingAccountName("event-a", "  Cafe\u0301  ") };

        var result = AccountOpeningCalculator.Open(
            130,
            requestedKind,
            " event-a ",
            "Café",
            false,
            existing);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(DomainErrorCode.DuplicateName, result.Error!.Code);
    }

    [TestMethod]
    public void Same_normalized_name_is_allowed_in_different_event()
    {
        var existing = new[] { new ExistingAccountName("event-a", "Cafe\u0301") };

        var result = AccountOpeningCalculator.Open(
            130,
            AccountKind.Person,
            "event-b",
            "Café",
            false,
            existing);

        Assert.IsTrue(result.IsSuccess);
    }

    [TestMethod]
    public void Name_comparison_is_NFC_and_trim_aware()
    {
        var composed = IdentifierCalculator.NormalizeName("  Café ");
        var decomposed = IdentifierCalculator.NormalizeName("Cafe\u0301");
        var duplicate = AccountOpeningCalculator.Open(
            102,
            AccountKind.Person,
            "event",
            "Cafe\u0301",
            false,
            [new ExistingAccountName("event", "Café")]);

        Assert.IsTrue(composed.IsSuccess);
        Assert.IsTrue(decomposed.IsSuccess);
        Assert.AreEqual("Café", composed.Value.Value);
        Assert.AreEqual(composed.Value.Value, decomposed.Value.Value);
        Assert.AreEqual(DomainErrorCode.DuplicateName, duplicate.Error!.Code);
    }

    [TestMethod]
    public void Name_comparison_is_case_sensitive()
    {
        var result = AccountOpeningCalculator.Open(
            102,
            AccountKind.Person,
            "event",
            "alice",
            false,
            [new ExistingAccountName("event", "Alice")]);

        Assert.IsTrue(result.IsSuccess);
    }

    [TestMethod]
    public void Event_code_comparison_is_case_sensitive()
    {
        var result = AccountOpeningCalculator.Open(
            102,
            AccountKind.Person,
            "Event",
            "Alice",
            false,
            [new ExistingAccountName("event", "Alice")]);

        Assert.IsTrue(result.IsSuccess);
    }

    [TestMethod]
    [DataRow(null, IdentifierField.EventCode, DomainErrorCode.InvalidEventCode)]
    [DataRow("", IdentifierField.EventCode, DomainErrorCode.InvalidEventCode)]
    [DataRow("  ", IdentifierField.EventCode, DomainErrorCode.InvalidEventCode)]
    [DataRow("event\tcode", IdentifierField.EventCode, DomainErrorCode.InvalidEventCode)]
    [DataRow("event\ncode", IdentifierField.EventCode, DomainErrorCode.InvalidEventCode)]
    [DataRow(null, IdentifierField.Name, DomainErrorCode.InvalidName)]
    [DataRow("", IdentifierField.Name, DomainErrorCode.InvalidName)]
    [DataRow("  ", IdentifierField.Name, DomainErrorCode.InvalidName)]
    [DataRow("name\0code", IdentifierField.Name, DomainErrorCode.InvalidName)]
    [DataRow("name\u001fcode", IdentifierField.Name, DomainErrorCode.InvalidName)]
    public void Identifiers_reject_empty_whitespace_only_and_control_characters(
        string? value,
        IdentifierField field,
        DomainErrorCode expected)
    {
        var result = IdentifierCalculator.Normalize(value, field);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(expected, result.Error!.Code);
    }

    [TestMethod]
    [DataRow("\t event \r\n", IdentifierField.EventCode, "event")]
    [DataRow("\r\n Alice \t", IdentifierField.Name, "Alice")]
    public void Identifiers_trim_control_whitespace_at_boundaries_before_control_validation(
        string value,
        IdentifierField field,
        string expected)
    {
        var result = IdentifierCalculator.Normalize(value, field);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(expected, result.Value.Value);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Person_opening_preserves_bank_role(bool bankRole)
    {
        var result = AccountOpeningCalculator.Open(
            101,
            AccountKind.Person,
            "event",
            "Alice",
            bankRole,
            []);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(bankRole, result.Value.Account.BankRole);
    }

    [TestMethod]
    public void Business_opening_rejects_true_bank_role_without_changes()
    {
        var existing = new[] { new ExistingAccountName("event", "Existing") };
        var snapshot = existing[0];

        var result = AccountOpeningCalculator.Open(
            102,
            AccountKind.Business,
            " event ",
            " Shop ",
            true,
            existing);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(DomainErrorCode.BankRoleNotAllowed, result.Error!.Code);
        Assert.AreEqual(snapshot, existing[0]);
    }

    [TestMethod]
    public void Rejection_does_not_modify_counter_or_supplied_state()
    {
        var counter = 150;
        var counterBefore = counter;
        var existing = new[] { new ExistingAccountName(" event-a ", "Alice") };
        var snapshot = existing[0];
        var eventCode = "event-a";
        var name = "Alice";

        var result = AccountOpeningCalculator.Open(counter, AccountKind.Person, eventCode, name, false, existing);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(DomainErrorCode.DuplicateName, result.Error!.Code);
        Assert.AreEqual(counterBefore, counter);
        Assert.AreEqual("event-a", eventCode);
        Assert.AreEqual("Alice", name);
        Assert.AreEqual(snapshot, existing[0]);
        Assert.AreEqual(" event-a ", existing[0].EventCode);
        Assert.AreEqual("Alice", existing[0].Name);
    }
}
