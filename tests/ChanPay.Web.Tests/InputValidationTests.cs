using ChanPay.Web.Models;
using ChanPay.Web.Services;
using System.Text.Json;

namespace ChanPay.Web.Tests;

[TestClass]
public sealed class InputValidationTests
{
    [TestMethod]
    [DataRow("1")]
    [DataRow("999999999999999999999999999999999999")]
    public void PositiveIntegerAmountsAreAccepted(string value) => Assert.IsTrue(InputValidation.IsPositiveAmount(value));

    [TestMethod]
    [DataRow("")]
    [DataRow("0")]
    [DataRow("-1")]
    [DataRow("1.5")]
    [DataRow("01")]
    [DataRow("１")]
    [DataRow("1e2")]
    public void InvalidAmountsAreRejected(string value) => Assert.IsFalse(InputValidation.IsPositiveAmount(value));

    [TestMethod]
    public void QrJsonIsParsedAsIdentity()
    {
        var identity = InputValidation.ParseQr("{\"v\":1,\"eventCode\":\" event-1 \",\"nickname\":\" たろう \"}");
        Assert.AreEqual(new QrIdentity("event-1", "たろう"), identity);
    }

    [TestMethod]
    [DataRow("not-json")]
    [DataRow("[]")]
    [DataRow("null")]
    [DataRow("{\"v\":1.5,\"eventCode\":\"event\",\"nickname\":\"name\"}")]
    [DataRow("{\"v\":99999999999999999999,\"eventCode\":\"event\",\"nickname\":\"name\"}")]
    [DataRow("{\"v\":2,\"eventCode\":\"event\",\"nickname\":\"name\"}")]
    [DataRow("{\"v\":1,\"eventCode\":\"\",\"nickname\":\"name\"}")]
    public void InvalidQrIsRejected(string value) => Assert.Throws<JsonException>(() => InputValidation.ParseQr(value));

    [TestMethod]
    public void TransactionKindsHaveJapaneseNames()
    {
        Assert.AreEqual("取消", InputValidation.TransactionName("reversal"));
        Assert.AreEqual("預入", InputValidation.TransactionName("deposit"));
    }
}
