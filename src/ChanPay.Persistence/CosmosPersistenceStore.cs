using System.Globalization;
using System.Net;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChanPay.Application;
using ChanPay.Domain;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;

namespace ChanPay.Persistence;

public sealed partial class CosmosPersistenceStore :
    IEventCreationStore,
    IEventQueryStore,
    ISessionStore,
    IAccountOpeningStore,
    IBankRoleStore,
    ITransactionApplicationStore,
    IAccountQueryStore,
    IHistoryQueryStore,
    IOperationQueryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan CursorLifetime = TimeSpan.FromHours(1);
    private readonly Container _container;
    private readonly ILogger<CosmosPersistenceStore> _logger;
    private readonly TimeProvider _clock;

    public CosmosPersistenceStore(Container container, ILogger<CosmosPersistenceStore> logger, TimeProvider? clock = null)
    {
        _container = container ?? throw new ArgumentNullException(nameof(container));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? TimeProvider.System;
    }

    private async Task<ItemResponse<T>?> ReadItemOrNullAsync<T>(string id, CancellationToken cancellationToken)
    {
        try
        {
            return await _container.ReadItemAsync<T>(id, AppPartition, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<EventDocument?> FindEventByIdAsync(string eventId, CancellationToken cancellationToken)
    {
        var query = new QueryDefinition("SELECT TOP 1 * FROM c WHERE c.type = @type AND c.eventId = @eventId")
            .WithParameter("@type", CosmosDocumentTypes.Event)
            .WithParameter("@eventId", eventId);
        var page = await ReadPageAsync<EventDocument>(query, null, 1, cancellationToken).ConfigureAwait(false);
        return page.Items.FirstOrDefault();
    }

    private async Task<EventDocument?> FindEventByCodeAsync(string normalizedCode, CancellationToken cancellationToken)
    {
        var response = await ReadItemOrNullAsync<EventDocument>(CosmosDocumentIds.Event(normalizedCode), cancellationToken).ConfigureAwait(false);
        if (response is null)
            return null;
        if (!string.Equals(response.Resource.Code, normalizedCode, StringComparison.Ordinal))
            throw new InvalidOperationException("Event-code hash collision detected in Cosmos DB.");
        return response.Resource;
    }

    private async Task<ItemResponse<AccountDocument>?> ReadAccountAsync(string number, CancellationToken cancellationToken) =>
        await ReadItemOrNullAsync<AccountDocument>(CosmosDocumentIds.Account(number), cancellationToken).ConfigureAwait(false);

    private async Task<ItemResponse<TransactionDocument>?> ReadTransactionAsync(string transactionId, CancellationToken cancellationToken) =>
        await ReadItemOrNullAsync<TransactionDocument>(CosmosDocumentIds.Transaction(transactionId), cancellationToken).ConfigureAwait(false);

    private async Task<ItemResponse<OperationDocument>?> ReadOperationAsync(string actorId, string operationKey, CancellationToken cancellationToken) =>
        await ReadItemOrNullAsync<OperationDocument>(CosmosDocumentIds.Operation(actorId, operationKey), cancellationToken).ConfigureAwait(false);

    private async Task<ItemResponse<CounterDocument>> EnsureCounterAsync(CancellationToken cancellationToken)
    {
        var id = "counter:account";
        var response = await ReadItemOrNullAsync<CounterDocument>(id, cancellationToken).ConfigureAwait(false);
        if (response is not null)
            return response;

        var initial = new CounterDocument(id, CosmosDocumentTypes.Counter, CosmosDocumentTypes.Partition, 1,
            AccountOpeningCalculator.FirstAccountNumber);
        try
        {
            return await _container.CreateItemAsync(initial, AppPartition, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
        {
            return await _container.ReadItemAsync<CounterDocument>(id, AppPartition, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<PageResult<T>> ReadPageAsync<T>(QueryDefinition query, string? continuationToken, int pageSize, CancellationToken cancellationToken)
    {
        using var iterator = _container.GetItemQueryIterator<T>(query, continuationToken,
            new QueryRequestOptions { PartitionKey = AppPartition, MaxItemCount = pageSize + 1 });
        var items = new List<T>(pageSize + 1);
        var nextToken = continuationToken;
        while (iterator.HasMoreResults && items.Count <= pageSize)
        {
            var response = await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false);
            items.AddRange(response);
            nextToken = response.ContinuationToken;
            if (nextToken is null)
                break;
        }
        var hasMore = items.Count > pageSize;
        if (hasMore)
            items.RemoveAt(pageSize);
        return new PageResult<T>(items, hasMore ? nextToken : null);
    }

    private async Task<string?> ResolveContinuationAsync(
        string? cursor,
        string actorId,
        string? eventId,
        string? accountNumber,
        string? number,
        string? normalizedName,
        CancellationToken cancellationToken)
    {
        if (cursor is null)
            return null;

        var response = await ReadItemOrNullAsync<CursorDocument>(CosmosDocumentIds.Cursor(cursor), cancellationToken).ConfigureAwait(false);
        var document = response?.Resource;
        if (document is null || DateTimeOffset.TryParse(document.ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt) is false ||
            expiresAt <= _clock.GetUtcNow() || document.ActorId != actorId || document.EventId != eventId ||
            document.AccountNumber != accountNumber || document.Number != number || document.NormalizedName != normalizedName)
            throw new InvalidCursorException();
        return document.ContinuationToken;
    }

    private async Task<string?> CreateCursorAsync(
        string? continuationToken,
        string actorId,
        string? eventId,
        string? accountNumber,
        string? number,
        string? normalizedName,
        CancellationToken cancellationToken)
    {
        if (continuationToken is null)
            return null;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var expiresAt = _clock.GetUtcNow() + CursorLifetime;
            var document = new CursorDocument(CosmosDocumentIds.Cursor(token), CosmosDocumentTypes.Cursor,
                CosmosDocumentTypes.Partition, 1, actorId, eventId, accountNumber, number, normalizedName,
                continuationToken, expiresAt.ToString("O", CultureInfo.InvariantCulture), (int)CursorLifetime.TotalSeconds);
            try
            {
                await _container.CreateItemAsync(document, AppPartition, cancellationToken: cancellationToken).ConfigureAwait(false);
                return token;
            }
            catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.Conflict && attempt < 2)
            {
                _logger.LogWarning(exception, "Cosmos cursor ID collision; generating another opaque token.");
            }
        }

        throw new InvalidOperationException("Could not allocate a unique continuation cursor.");
    }

    private async Task<bool> IsEventPresentAsync(string eventId, CancellationToken cancellationToken) =>
        await FindEventByIdAsync(eventId, cancellationToken).ConfigureAwait(false) is not null;

    private static PartitionKey AppPartition => new(CosmosDocumentTypes.Partition);

    private static string Kind(AccountKind kind) => kind switch
    {
        AccountKind.Person => "person",
        AccountKind.Business => "business",
        _ => throw new InvalidOperationException("Unknown account kind in persisted data.")
    };

    private static AccountKind ParseKind(string kind) => kind switch
    {
        "person" => AccountKind.Person,
        "business" => AccountKind.Business,
        _ => throw new InvalidOperationException("Unknown account kind in Cosmos DB.")
    };

    private static string TransactionKindName(TransactionKind kind) => kind switch
    {
        TransactionKind.Opening => "opening",
        TransactionKind.Payment => "payment",
        TransactionKind.Salary => "salary",
        TransactionKind.Deposit => "deposit",
        TransactionKind.Withdrawal => "withdrawal",
        TransactionKind.Reversal => "reversal",
        _ => throw new InvalidOperationException("Unknown transaction kind.")
    };

    private static TransactionKind ParseTransactionKind(string kind) => kind switch
    {
        "opening" => TransactionKind.Opening,
        "payment" => TransactionKind.Payment,
        "salary" => TransactionKind.Salary,
        "deposit" => TransactionKind.Deposit,
        "withdrawal" => TransactionKind.Withdrawal,
        "reversal" => TransactionKind.Reversal,
        _ => throw new InvalidOperationException("Unknown transaction kind in Cosmos DB.")
    };

    private static AccountDetails ToDetails(AccountDocument document) => new(
        document.EventId, document.Number, ParseKind(document.Kind), document.Name,
        BigInteger.Parse(document.Balance, CultureInfo.InvariantCulture), document.BankRole);

    private static SessionAccount ToSessionAccount(AccountDocument document) => new(
        document.EventId, document.Number, ParseKind(document.Kind), document.BankRole);

    private static AccountReference? ToReference(string? eventId, string? number, string? kind) =>
        number is null || eventId is null || kind is null ? null : new AccountReference(eventId, number, ParseKind(kind));

    private static TransactionDocument ToDocument(TransactionApplicationHistoryEntry history, string? sourceName,
        string? destinationName, bool reversed = false) => new(
        CosmosDocumentIds.Transaction(history.Id), CosmosDocumentTypes.Transaction, CosmosDocumentTypes.Partition, 1,
        history.EventId, history.Id, TransactionKindName(history.Kind), history.OccurredAt.ToString("O", CultureInfo.InvariantCulture),
        history.Amount.ToString(), [.. new[] { history.Payer?.Number, history.Recipient?.Number }.Where(number => number is not null)!],
        history.Payer?.Number, history.Payer is null ? null : Kind(history.Payer.Value.Kind), sourceName,
        history.Recipient?.Number, history.Recipient is null ? null : Kind(history.Recipient.Value.Kind), destinationName,
        CreateChanges(history), reversed, history.OriginalTransactionId,
        history.DebitedFromOriginalRecipient?.ToString(CultureInfo.InvariantCulture));

    private static TransactionChange[] CreateChanges(TransactionApplicationHistoryEntry history)
    {
        if (history.Kind == TransactionKind.Reversal)
        {
            var debited = history.DebitedFromOriginalRecipient ?? BigInteger.Zero;
            return [
                new TransactionChange(history.Payer?.Number ?? string.Empty, (-debited).ToString(CultureInfo.InvariantCulture)),
                new TransactionChange(history.Recipient?.Number ?? string.Empty, history.Amount.Value.ToString(CultureInfo.InvariantCulture))
            ];
        }
        if (history.Payer is not null && history.Recipient is not null)
        {
            return [
                new TransactionChange(history.Payer.Value.Number, (-history.Amount.Value).ToString(CultureInfo.InvariantCulture)),
                new TransactionChange(history.Recipient.Value.Number, history.Amount.Value.ToString(CultureInfo.InvariantCulture))
            ];
        }
        var single = history.Payer ?? history.Recipient;
        if (single is null)
            return [];
        var delta = history.Kind == TransactionKind.Deposit ? history.Amount.Value : -history.Amount.Value;
        return [new TransactionChange(single.Value.Number, delta.ToString(CultureInfo.InvariantCulture))];
    }

    private static OriginalTransaction ToOriginal(TransactionDocument document) => new(
        document.TransactionId, ParseTransactionKind(document.Kind), document.EventId,
        ToReference(document.EventId, document.PayerNumber, document.PayerKind),
        ToReference(document.EventId, document.RecipientNumber, document.RecipientKind),
        document.Kind == "opening" && document.Amount == "0" ? PointAmount.Zero : ParseAmount(document.Amount),
        document.IsReversed);

    private static PointAmount ParseAmount(string value) =>
        PointAmount.TryParse(value, out var amount) ? amount : throw new InvalidOperationException("Invalid amount in Cosmos DB.");

    private static string Access(OperationAccess access) => access switch
    {
        OperationAccess.Admin => "admin",
        OperationAccess.Bank => "bank",
        OperationAccess.Store => "store",
        _ => throw new InvalidOperationException("Unknown operation access.")
    };

    private static string State(OperationState state) => state switch
    {
        OperationState.Succeeded => "succeeded",
        OperationState.Rejected => "rejected",
        _ => throw new InvalidOperationException("Only settled operation states can be stored.")
    };

    private static OperationDocument NewOperation<TDecision>(string actorId, string operationKey, string? eventId,
        string requestHash, string decisionType, TDecision decision, OperationAccess access, OperationState state,
        int status, object result, DateTimeOffset now) => new(
        CosmosDocumentIds.Operation(actorId, operationKey), CosmosDocumentTypes.Operation,
        CosmosDocumentTypes.Partition, 1, actorId, eventId, requestHash, decisionType,
        JsonSerializer.Serialize(decision, JsonOptions), State(state), Access(access), status,
        JsonSerializer.Serialize(result, JsonOptions), now.ToString("O", CultureInfo.InvariantCulture),
        now.ToString("O", CultureInfo.InvariantCulture));

    private static object ErrorJson(string code, string message = "操作が拒否されました。") => new
    {
        error = new { code, message, field = (string?)null, requestId = (string?)null }
    };

    private static string ApiCode<T>(T code) where T : struct, Enum =>
        string.Concat(code.ToString().Select((character, index) =>
            char.IsUpper(character) && index > 0 ? "_" + character : character.ToString())).ToUpperInvariant();

    private async Task<BatchOutcome> ExecuteBatchAsync(TransactionalBatch batch, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await batch.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return BatchOutcome.Succeeded;
            var rootStatus = response.StatusCode;
            for (var index = 0; index < response.Count; index++)
            {
                var status = response[index].StatusCode;
                if (status != HttpStatusCode.FailedDependency)
                {
                    rootStatus = status;
                    break;
                }
            }
            _logger.LogWarning("Cosmos transactional batch failed with HTTP {StatusCode}.", (int)rootStatus);
            return rootStatus is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound
                ? BatchOutcome.ConditionFailed
                : rootStatus == HttpStatusCode.TooManyRequests
                    ? BatchOutcome.FailedBeforeCommit
                    : BatchOutcome.OutcomeUnknown;
        }
        catch (CosmosException exception)
        {
            _logger.LogWarning(exception, "Cosmos transactional batch response was unavailable (HTTP {StatusCode}).", (int)exception.StatusCode);
            return exception.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound
                ? BatchOutcome.ConditionFailed
                : exception.StatusCode == HttpStatusCode.TooManyRequests
                    ? BatchOutcome.FailedBeforeCommit
                    : BatchOutcome.OutcomeUnknown;
        }
    }

    private async Task<T?> ReadDecisionAsync<T>(OperationDocument? operation, string expectedKind, CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        if (operation is null)
            return default;
        if (operation.DecisionType != expectedKind)
            return default;
        return JsonSerializer.Deserialize<T>(operation.DecisionJson, JsonOptions);
    }

    private static bool IsConditionFailure(BatchOutcome outcome) => outcome == BatchOutcome.ConditionFailed;

    private enum BatchOutcome { Succeeded, ConditionFailed, FailedBeforeCommit, OutcomeUnknown }

    private sealed record PageResult<T>(IReadOnlyList<T> Items, string? ContinuationToken);

    private sealed class InvalidCursorException : Exception;
}
