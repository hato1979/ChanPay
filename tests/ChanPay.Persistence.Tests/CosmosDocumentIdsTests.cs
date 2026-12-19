using ChanPay.Persistence;

namespace ChanPay.Persistence.Tests;

[TestClass]
public sealed class CosmosDocumentIdsTests
{
    [TestMethod]
    public void EventAndNameIdsAreDeterministicAndDoNotContainTheirKeys()
    {
        var eventId = CosmosDocumentIds.Event("winter-market");
        var nameId = CosmosDocumentIds.NameClaim("event-1", "blue shop");

        Assert.AreEqual(eventId, CosmosDocumentIds.Event("winter-market"));
        Assert.AreEqual(nameId, CosmosDocumentIds.NameClaim("event-1", "blue shop"));
        Assert.IsFalse(eventId.Contains("winter-market", StringComparison.Ordinal));
        Assert.IsFalse(nameId.Contains("blue shop", StringComparison.Ordinal));
    }

    [TestMethod]
    public void LengthPrefixedHashSeparatesDifferentInputTuples()
    {
        Assert.AreNotEqual(
            CosmosDocumentIds.NameClaim("ab", "c"),
            CosmosDocumentIds.NameClaim("a", "bc"));
        Assert.AreNotEqual(
            CosmosDocumentIds.Operation("actor", "key"),
            CosmosDocumentIds.Operation("actor:key", ""));
    }

    [TestMethod]
    public void OperationAndSessionIdsUseDifferentNamespaces()
    {
        var tokenHash = new string('A', 64);
        Assert.AreNotEqual(
            CosmosDocumentIds.Operation("actor", tokenHash),
            CosmosDocumentIds.Session(tokenHash));
    }
}
