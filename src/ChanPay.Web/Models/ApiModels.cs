namespace ChanPay.Web.Models;

public sealed record SessionRequest(string Mode, string Name, string? EventCode = null);
public sealed record SessionResponse(string SessionToken, DateTime ExpiresAt, Principal Principal);
public sealed record Principal(string Kind, string? Number, string? EventId, bool BankRole);
public sealed record EventItem(string EventId, string Code);
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);
public sealed record AccountResponse(string Number, string EventId, string Kind, string Name, string Balance, bool? BankRole = null);
public sealed record TargetResponse(string Number, string Name);
public sealed record PaymentTargetRequest(string EventCode, string Nickname);
public sealed record PaymentRequest(string EventCode, string Nickname, string Amount);
public sealed record SalaryRequest(string DestinationNumber, string Amount);
public sealed record TransferResult(string TransactionId, string Amount, AccountRef Source, AccountRef Destination);
public sealed record AccountRef(string Number, string Name);
public sealed record CashRequest(string Number, string Kind, string Amount);
public sealed record CashResult(string TransactionId, string Number, string Kind, string Amount, string Balance);
public sealed record ReversalResult(string TransactionId, string OriginalTransactionId, string Amount);
public sealed record CreateEventRequest(string Code);
public sealed record CreateAccountRequest(string Kind, string Name, bool BankRole);
public sealed record BankRoleRequest(bool Enabled);
public sealed record TransactionResponse(
    string Id, string Kind, string OccurredAt, string Amount,
    AccountRef? Source, AccountRef? Destination, bool Reversed,
    string? OriginalTransactionId);
public sealed record OperationResponse(string State, int? HttpStatus, object? Result);
public sealed record ApiErrorEnvelope(ApiError Error);
public sealed record ApiError(string Code, string Message, string? Field, string? RequestId);
public sealed record QrIdentity(string EventCode, string Nickname);
