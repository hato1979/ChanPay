namespace ChanPay.Persistence;

internal static class CosmosDocumentTypes
{
    public const string Event = "event";
    public const string Counter = "counter";
    public const string NameClaim = "nameClaim";
    public const string Account = "account";
    public const string Transaction = "transaction";
    public const string Operation = "operation";
    public const string Session = "session";
    public const string Cursor = "cursor";
    public const string Partition = "app";
}

internal sealed record EventDocument(
    string Id, string Type, string Partition, int SchemaVersion, string EventId, string Code, string CreatedAt);

internal sealed record CounterDocument(
    string Id, string Type, string Partition, int SchemaVersion, int NextAccountNumber);

internal sealed record NameClaimDocument(
    string Id, string Type, string Partition, int SchemaVersion, string EventId, string NormalizedName, string Number);

internal sealed record AccountDocument(
    string Id, string Type, string Partition, int SchemaVersion, string EventId, string Number, string Kind,
    string Name, string Balance, bool BankRole, string CreatedAt);

internal sealed record StoredParty(string Number, string Name);

internal sealed record TransactionChange(string Number, string Delta);

internal sealed record TransactionDocument(
    string Id, string Type, string Partition, int SchemaVersion, string EventId, string TransactionId,
    string Kind, string OccurredAt, string Amount, string[] AccountNumbers, string? PayerNumber,
    string? PayerKind, string? PayerName, string? RecipientNumber, string? RecipientKind,
    string? RecipientName, TransactionChange[] Changes, bool IsReversed,
    string? OriginalTransactionId, string? DebitedFromOriginalRecipient);

internal sealed record OperationDocument(
    string Id, string Type, string Partition, int SchemaVersion, string ActorId, string? EventId,
    string RequestHash, string DecisionType, string DecisionJson, string State, string Access,
    int HttpStatus, string ResultJson, string CreatedAt, string UpdatedAt);

internal sealed record SessionDocument(
    string Id, string Type, string Partition, int SchemaVersion, string Kind, string? EventId,
    string? Number, string ExpiresAt, int Ttl);

internal sealed record CursorDocument(
    string Id, string Type, string Partition, int SchemaVersion, string ActorId, string? EventId,
    string? AccountNumber, string? Number, string? NormalizedName, string ContinuationToken,
    string ExpiresAt, int Ttl);
