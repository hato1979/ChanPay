using System.Numerics;

namespace ChanPay.Domain.Tests;

[TestClass]
public sealed class PointAmountZeroTests
{
    [TestMethod]
    public void ZeroIsRepresentableForZeroValueOpeningHistoryButNotAsUserInput()
    {
        Assert.AreEqual(BigInteger.Zero, PointAmount.Zero.Value);
        Assert.IsFalse(PointAmount.TryParse("0", out _));
    }
}
