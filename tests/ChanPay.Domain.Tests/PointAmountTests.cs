using System.Numerics;

namespace ChanPay.Domain.Tests;

[TestClass]
public sealed class PointAmountTests
{
    [TestMethod]
    [DataRow("1")]
    [DataRow("30")]
    [DataRow("100")]
    [DataRow("150")]
    public void Accepts_positive_ascii_decimal_integers(string text)
    {
        Assert.IsTrue(PointAmount.TryParse(text, out var amount));
        Assert.AreEqual(BigInteger.Parse(text), amount.Value);
        Assert.AreEqual(text, amount.ToString());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("0")]
    [DataRow("00")]
    [DataRow("01")]
    [DataRow("-1")]
    [DataRow("+1")]
    [DataRow("1.0")]
    [DataRow("1e3")]
    [DataRow(" 1")]
    [DataRow("1 ")]
    [DataRow("１")]
    [DataRow("12a")]
    public void Rejects_non_positive_or_non_canonical_values(string text)
    {
        Assert.IsFalse(PointAmount.TryParse(text, out _));
    }

    [TestMethod]
    public void Rejects_null_and_supports_arbitrary_precision()
    {
        Assert.IsFalse(PointAmount.TryParse(null, out _));

        var text = new string('9', 500);
        Assert.IsTrue(PointAmount.TryParse(text, out var amount));
        Assert.AreEqual(BigInteger.Parse(text), amount.Value);
        Assert.AreEqual(text, amount.ToString());
    }
}
