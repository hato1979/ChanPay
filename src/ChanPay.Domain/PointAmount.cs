using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;

namespace ChanPay.Domain;

public sealed record PointAmount
{
    private PointAmount(BigInteger value) => Value = value;

    public static PointAmount Zero { get; } = new(BigInteger.Zero);

    public BigInteger Value { get; }

    public static bool TryParse(string? text, [NotNullWhen(true)] out PointAmount? amount)
    {
        amount = null;
        if (string.IsNullOrEmpty(text) || text[0] is < '1' or > '9')
        {
            return false;
        }

        for (var index = 1; index < text.Length; index++)
        {
            if (text[index] is < '0' or > '9')
            {
                return false;
            }
        }

        if (!BigInteger.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        amount = new PointAmount(value);
        return true;
    }

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}
