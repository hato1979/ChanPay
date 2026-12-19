using System.Globalization;
using System.Numerics;
using System.Text;

namespace ChanPay.Domain;

public enum IdentifierField
{
    EventCode,
    Name
}

public sealed record IdentifierValue(string Value);

public sealed record ExistingAccountName(string EventCode, string Name);

public sealed record OpenedAccount(
    string EventCode,
    string Number,
    AccountKind Kind,
    string Name,
    BigInteger Balance,
    bool BankRole);

public sealed record OpeningHistoryEntry(
    string EventCode,
    string AccountNumber,
    TransactionKind Kind,
    BigInteger Amount);

public sealed record AccountOpeningChanges(
    int NextAccountNumber,
    OpenedAccount Account,
    OpeningHistoryEntry OpeningHistory);

public static class IdentifierCalculator
{
    public static DomainResult<IdentifierValue> NormalizeEventCode(string? value) =>
        Normalize(value, IdentifierField.EventCode);

    public static DomainResult<IdentifierValue> NormalizeName(string? value) =>
        Normalize(value, IdentifierField.Name);

    public static DomainResult<IdentifierValue> Normalize(string? value, IdentifierField field)
    {
        var invalidCode = field == IdentifierField.EventCode
            ? DomainErrorCode.InvalidEventCode
            : DomainErrorCode.InvalidName;

        if (string.IsNullOrEmpty(value))
        {
            return DomainResult<IdentifierValue>.Failure(invalidCode);
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0 || ContainsControlCharacter(trimmed))
        {
            return DomainResult<IdentifierValue>.Failure(invalidCode);
        }

        try
        {
            return DomainResult<IdentifierValue>.Success(
                new IdentifierValue(trimmed.Normalize(NormalizationForm.FormC)));
        }
        catch (ArgumentException)
        {
            return DomainResult<IdentifierValue>.Failure(invalidCode);
        }
    }

    private static bool ContainsControlCharacter(string value)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character))
            {
                return true;
            }
        }

        return false;
    }
}

public static class AccountOpeningCalculator
{
    public const int FirstAccountNumber = 101;
    public const int ExhaustedCounter = 1000;

    public static DomainResult<AccountOpeningChanges> Open(
        int nextAccountNumber,
        AccountKind kind,
        string? eventCode,
        string? name,
        bool bankRole,
        IEnumerable<ExistingAccountName>? existingNames)
    {
        var eventResult = IdentifierCalculator.NormalizeEventCode(eventCode);
        if (!eventResult.IsSuccess)
        {
            return DomainResult<AccountOpeningChanges>.Failure(eventResult.Error!.Code);
        }

        var nameResult = IdentifierCalculator.NormalizeName(name);
        if (!nameResult.IsSuccess)
        {
            return DomainResult<AccountOpeningChanges>.Failure(nameResult.Error!.Code);
        }

        if (kind is not (AccountKind.Person or AccountKind.Business))
        {
            return DomainResult<AccountOpeningChanges>.Failure(DomainErrorCode.WrongAccountKind);
        }

        if (kind == AccountKind.Business && bankRole)
        {
            return DomainResult<AccountOpeningChanges>.Failure(DomainErrorCode.BankRoleNotAllowed);
        }

        if (nextAccountNumber < FirstAccountNumber || nextAccountNumber > ExhaustedCounter)
        {
            return DomainResult<AccountOpeningChanges>.Failure(DomainErrorCode.InvalidCounter);
        }

        if (nextAccountNumber == ExhaustedCounter)
        {
            return DomainResult<AccountOpeningChanges>.Failure(DomainErrorCode.AccountNumbersExhausted);
        }

        if (existingNames is null)
        {
            return DomainResult<AccountOpeningChanges>.Failure(DomainErrorCode.InvalidExistingState);
        }

        var normalizedEvent = eventResult.Value.Value;
        var normalizedName = nameResult.Value.Value;
        foreach (var existing in existingNames)
        {
            if (existing is null)
            {
                return DomainResult<AccountOpeningChanges>.Failure(DomainErrorCode.InvalidExistingState);
            }

            var existingEvent = IdentifierCalculator.NormalizeEventCode(existing.EventCode);
            var existingName = IdentifierCalculator.NormalizeName(existing.Name);
            if (!existingEvent.IsSuccess || !existingName.IsSuccess)
            {
                return DomainResult<AccountOpeningChanges>.Failure(DomainErrorCode.InvalidExistingState);
            }

            if (string.Equals(existingEvent.Value.Value, normalizedEvent, StringComparison.Ordinal) &&
                string.Equals(existingName.Value.Value, normalizedName, StringComparison.Ordinal))
            {
                return DomainResult<AccountOpeningChanges>.Failure(DomainErrorCode.DuplicateName);
            }
        }

        var balance = kind == AccountKind.Person ? BigInteger.Parse("3000", CultureInfo.InvariantCulture) : BigInteger.Zero;
        var number = nextAccountNumber.ToString(CultureInfo.InvariantCulture);
        var account = new OpenedAccount(normalizedEvent, number, kind, normalizedName, balance, bankRole);
        var history = new OpeningHistoryEntry(normalizedEvent, number, TransactionKind.Opening, balance);

        return DomainResult<AccountOpeningChanges>.Success(
            new AccountOpeningChanges(nextAccountNumber + 1, account, history));
    }
}
