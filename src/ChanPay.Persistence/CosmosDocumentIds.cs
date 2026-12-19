using System.Security.Cryptography;
using System.Text;

namespace ChanPay.Persistence;

public static class CosmosDocumentIds
{
    public static string Event(string normalizedCode) => $"event:{Hash("event-v1", normalizedCode)}";

    public static string NameClaim(string eventId, string normalizedName) =>
        $"name:{Hash("name-v1", eventId, normalizedName)}";

    public static string Account(string number) => $"account:{number}";

    public static string Transaction(string transactionId) => $"transaction:{transactionId}";

    public static string Operation(string actorId, string operationKey) =>
        $"operation:{Hash("operation-v1", actorId, operationKey)}";

    public static string Session(string tokenHash) => $"session:{tokenHash}";

    public static string Cursor(string token) => $"cursor:{Hash("cursor-v1", token)}";

    private static string Hash(params string[] values)
    {
        var builder = new StringBuilder();
        foreach (var value in values)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            builder.Append(bytes.Length).Append(':').Append(value);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }
}
