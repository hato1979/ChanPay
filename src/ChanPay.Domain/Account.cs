using System.Numerics;

namespace ChanPay.Domain;

public enum AccountKind
{
    Person,
    Business
}

public readonly record struct AccountReference(string EventId, string Number, AccountKind Kind);

public sealed record AccountState
{
    public AccountState(string eventId, string number, AccountKind kind, BigInteger balance)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        ArgumentException.ThrowIfNullOrWhiteSpace(number);
        ArgumentOutOfRangeException.ThrowIfNegative(balance, nameof(balance));

        Reference = new AccountReference(eventId, number, kind);
        Balance = balance;
    }

    public AccountReference Reference { get; }
    public string EventId => Reference.EventId;
    public string Number => Reference.Number;
    public AccountKind Kind => Reference.Kind;
    public BigInteger Balance { get; }

    public AccountState WithBalance(BigInteger balance) => new(EventId, Number, Kind, balance);
}
