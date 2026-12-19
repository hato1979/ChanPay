using System.Globalization;
using System.Net;
using System.Numerics;
using System.Text.Json;
using ChanPay.Application;
using ChanPay.Domain;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;

namespace ChanPay.Persistence;

public sealed partial class CosmosPersistenceStore
{
    public async Task<BankRoleSnapshot?> ReadAsync(BankRoleRead request, CancellationToken cancellationToken)
    {
        try
        {
            var actorResponse = request.ActorNumber is null
                ? null
                : await ReadAccountAsync(request.ActorNumber, cancellationToken).ConfigureAwait(false);
            var targetResponse = await ReadAccountAsync(request.TargetNumber, cancellationToken).ConfigureAwait(false);
            var operationResponse = await ReadOperationAsync(request.ActorId, request.OperationKey.ToString("D"), cancellationToken).ConfigureAwait(false);
            return new BankRoleSnapshot(ToBankRoleAccount(actorResponse), ToBankRoleAccount(targetResponse),
                ToBankRoleDecision(operationResponse?.Resource));
        }
        catch (CosmosException exception)
        {
            _logger.LogWarning(exception, "Cosmos bank-role read failed with HTTP {StatusCode}.", (int)exception.StatusCode);
            return null;
        }
    }

    public async Task<BankRoleCommit> CommitAsync(BankRoleWrite request, CancellationToken cancellationToken)
    {
        try
        {
            var actorResponse = request.Read.ActorNumber is null
                ? null
                : await ReadAccountAsync(request.Read.ActorNumber, cancellationToken).ConfigureAwait(false);
            var targetResponse = await ReadAccountAsync(request.Read.TargetNumber, cancellationToken).ConfigureAwait(false);
            if (ToBankRoleAccount(actorResponse) != request.Actor || ToBankRoleAccount(targetResponse) != request.Target)
                return new BankRoleCommit(BankRoleCommitStatus.ConditionFailed, null);

            var existingResponse = await ReadOperationAsync(request.Read.ActorId, request.Read.OperationKey.ToString("D"), cancellationToken).ConfigureAwait(false);
            if (existingResponse is not null)
            {
                var existing = existingResponse.Resource;
                if (existing.DecisionType != nameof(BankRoleDecision) || existing.RequestHash != request.RequestHash)
                    return new BankRoleCommit(BankRoleCommitStatus.Committed,
                        new BankRoleDecision($"conflict:{existing.RequestHash}", null, BankRoleError.IdempotencyConflict));
                return new BankRoleCommit(BankRoleCommitStatus.Committed, ToBankRoleDecision(existing));
            }

            if (request.Enabled is not null && targetResponse is null)
                return new BankRoleCommit(BankRoleCommitStatus.ConditionFailed, null);

            var decision = new BankRoleDecision(request.RequestHash, request.Enabled, request.Rejection);
            var status = decision.Error is null ? 200 : BankRoleRejectionStatus(decision.Error.Value);
            var operation = NewOperation(request.Read.ActorId, request.Read.OperationKey.ToString("D"),
                request.Read.EventId, request.RequestHash, nameof(BankRoleDecision), decision,
                request.Read.ActorId == "admin" ? OperationAccess.Admin : OperationAccess.Bank,
                decision.Error is null ? OperationState.Succeeded : OperationState.Rejected, status,
                decision.Error is null
                    ? new { number = request.Read.TargetNumber, bankRole = decision.Enabled }
                    : ErrorJson(ApiCode(decision.Error.Value)), _clock.GetUtcNow());

            var batch = _container.CreateTransactionalBatch(AppPartition);
            var actorAndTargetAreSame = actorResponse is not null && targetResponse is not null &&
                actorResponse.Resource.Number == targetResponse.Resource.Number;
            if (request.Enabled is not null)
            {
                var target = targetResponse!.Resource with { BankRole = request.Enabled.Value };
                batch.ReplaceItem(target.Id, target,
                    new TransactionalBatchItemRequestOptions { IfMatchEtag = request.Target!.Version });
            }
            else if (targetResponse is not null)
            {
                batch.ReplaceItem(targetResponse.Resource.Id, targetResponse.Resource,
                    new TransactionalBatchItemRequestOptions { IfMatchEtag = request.Target!.Version });
            }

            if (actorResponse is not null && !actorAndTargetAreSame)
            {
                batch.ReplaceItem(actorResponse.Resource.Id, actorResponse.Resource,
                    new TransactionalBatchItemRequestOptions { IfMatchEtag = request.Actor!.Version });
            }
            batch.CreateItem(operation);

            var outcome = await ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            return outcome switch
            {
                BatchOutcome.Succeeded => new BankRoleCommit(BankRoleCommitStatus.Committed, decision),
                BatchOutcome.ConditionFailed => new BankRoleCommit(BankRoleCommitStatus.ConditionFailed, null),
                _ => new BankRoleCommit(BankRoleCommitStatus.OutcomeUnknown, null)
            };
        }
        catch (CosmosException exception)
        {
            _logger.LogWarning(exception, "Cosmos bank-role commit failed with HTTP {StatusCode}.", (int)exception.StatusCode);
            return exception.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound
                ? new BankRoleCommit(BankRoleCommitStatus.ConditionFailed, null)
                : new BankRoleCommit(BankRoleCommitStatus.OutcomeUnknown, null);
        }
    }

    public async Task<AccountDetails?> GetAsync(string number, CancellationToken cancellationToken)
    {
        var response = await ReadAccountAsync(number, cancellationToken).ConfigureAwait(false);
        return response is null ? null : ToDetails(response.Resource);
    }

    public async Task<string?> FindEventIdAsync(string normalizedCode, CancellationToken cancellationToken)
    {
        var eventDocument = await FindEventByCodeAsync(normalizedCode, cancellationToken).ConfigureAwait(false);
        return eventDocument?.EventId;
    }

    public async Task<AccountDetails?> FindByNameAsync(string eventId, string normalizedName, CancellationToken cancellationToken)
    {
        var claimResponse = await ReadItemOrNullAsync<NameClaimDocument>(
            CosmosDocumentIds.NameClaim(eventId, normalizedName), cancellationToken).ConfigureAwait(false);
        if (claimResponse is null)
            return null;
        var claim = claimResponse.Resource;
        if (claim.EventId != eventId || claim.NormalizedName != normalizedName)
            throw new InvalidOperationException("Account-name hash collision detected in Cosmos DB.");
        var accountResponse = await ReadAccountAsync(claim.Number, cancellationToken).ConfigureAwait(false);
        if (accountResponse is null || accountResponse.Resource.EventId != eventId || accountResponse.Resource.Name != normalizedName)
            throw new InvalidOperationException("Name claim does not match its account document.");
        return ToDetails(accountResponse.Resource);
    }

    public async Task<AccountQueryResult> SearchAsync(AccountSearch search, CancellationToken cancellationToken)
    {
        string? continuation;
        try
        {
            continuation = await ResolveContinuationAsync(search.Cursor, search.ActorId, search.EventId,
                null, search.Number, search.NormalizedName, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidCursorException)
        {
            return new AccountQueryResult(AccountQueryStatus.InvalidCursor);
        }

        if (!await IsEventPresentAsync(search.EventId, cancellationToken).ConfigureAwait(false))
            return new AccountQueryResult(AccountQueryStatus.NotFound);

        var query = new QueryDefinition("SELECT * FROM c WHERE c.type = @type AND c.eventId = @eventId")
            .WithParameter("@type", CosmosDocumentTypes.Account)
            .WithParameter("@eventId", search.EventId);
        if (search.Number is not null)
            query = query.WithParameter("@number", search.Number);
        if (search.NormalizedName is not null)
            query = query.WithParameter("@name", search.NormalizedName);
        if (search.Number is not null)
            query = new QueryDefinition("SELECT * FROM c WHERE c.type = @type AND c.eventId = @eventId AND c.number = @number ORDER BY c.number")
                .WithParameter("@type", CosmosDocumentTypes.Account).WithParameter("@eventId", search.EventId).WithParameter("@number", search.Number);
        else if (search.NormalizedName is not null)
            query = new QueryDefinition("SELECT * FROM c WHERE c.type = @type AND c.eventId = @eventId AND c.name = @name ORDER BY c.number")
                .WithParameter("@type", CosmosDocumentTypes.Account).WithParameter("@eventId", search.EventId).WithParameter("@name", search.NormalizedName);
        else
            query = new QueryDefinition("SELECT * FROM c WHERE c.type = @type AND c.eventId = @eventId ORDER BY c.number")
                .WithParameter("@type", CosmosDocumentTypes.Account).WithParameter("@eventId", search.EventId);

        var page = await ReadPageAsync<AccountDocument>(query, continuation, search.PageSize, cancellationToken).ConfigureAwait(false);
        var next = await CreateCursorAsync(page.ContinuationToken, search.ActorId, search.EventId, null,
            search.Number, search.NormalizedName, cancellationToken).ConfigureAwait(false);
        return new AccountQueryResult(AccountQueryStatus.Success,
            Page: new AccountPage(page.Items.Select(ToDetails).ToArray(), next));
    }

    public async Task<HistoryQueryResult> QueryAsync(HistoryQuery query, CancellationToken cancellationToken)
    {
        string? continuation;
        try
        {
            continuation = await ResolveContinuationAsync(query.Cursor, query.ActorId, query.EventId,
                query.AccountNumber, null, null, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidCursorException)
        {
            return new HistoryQueryResult(HistoryQueryStatus.InvalidCursor);
        }

        if (!await IsEventPresentAsync(query.EventId, cancellationToken).ConfigureAwait(false))
            return new HistoryQueryResult(HistoryQueryStatus.NotFound);

        var sql = query.AccountNumber is null
            ? "SELECT * FROM c WHERE c.type = @type AND c.eventId = @eventId ORDER BY c.occurredAt DESC, c.transactionId DESC"
            : "SELECT * FROM c WHERE c.type = @type AND c.eventId = @eventId AND ARRAY_CONTAINS(c.accountNumbers, @number) ORDER BY c.occurredAt DESC, c.transactionId DESC";
        var definition = new QueryDefinition(sql).WithParameter("@type", CosmosDocumentTypes.Transaction)
            .WithParameter("@eventId", query.EventId);
        if (query.AccountNumber is not null)
            definition = definition.WithParameter("@number", query.AccountNumber);
        var page = await ReadPageAsync<TransactionDocument>(definition, continuation, query.PageSize, cancellationToken).ConfigureAwait(false);
        var next = await CreateCursorAsync(page.ContinuationToken, query.ActorId, query.EventId,
            query.AccountNumber, null, null, cancellationToken).ConfigureAwait(false);
        var items = page.Items.Select(ToHistoryItem).ToArray();
        return new HistoryQueryResult(HistoryQueryStatus.Success, new HistoryPage(items, next));
    }

    public async Task<SettledOperation?> FindAsync(string actorId, Guid operationKey, CancellationToken cancellationToken)
    {
        var response = await ReadOperationAsync(actorId, operationKey.ToString("D"), cancellationToken).ConfigureAwait(false);
        if (response is null)
            return null;
        var document = response.Resource;
        var state = document.State switch
        {
            "succeeded" => OperationState.Succeeded,
            "rejected" => OperationState.Rejected,
            _ => throw new InvalidOperationException("Unknown operation state in Cosmos DB.")
        };
        var access = document.Access switch
        {
            "admin" => OperationAccess.Admin,
            "bank" => OperationAccess.Bank,
            "store" => OperationAccess.Store,
            _ => throw new InvalidOperationException("Unknown operation access in Cosmos DB.")
        };
        using var result = JsonDocument.Parse(document.ResultJson);
        return new SettledOperation(document.ActorId, document.EventId, access, state,
            document.HttpStatus, result.RootElement.Clone());
    }

    private static BankRoleAccount? ToBankRoleAccount(ItemResponse<AccountDocument>? response)
    {
        if (response is null)
            return null;
        var document = response.Resource;
        return new BankRoleAccount(document.EventId, document.Number, ParseKind(document.Kind), document.BankRole, response.ETag);
    }

    private static BankRoleDecision? ToBankRoleDecision(OperationDocument? operation)
    {
        if (operation is null)
            return null;
        if (operation.DecisionType != nameof(BankRoleDecision))
            return new BankRoleDecision($"conflict:{operation.RequestHash}", null, BankRoleError.IdempotencyConflict);
        return JsonSerializer.Deserialize<BankRoleDecision>(operation.DecisionJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static int BankRoleRejectionStatus(BankRoleError error) => error switch
    {
        BankRoleError.Forbidden => 403,
        BankRoleError.AccountNotFound => 404,
        BankRoleError.IdempotencyConflict => 409,
        BankRoleError.StoreUnavailable => 503,
        _ => 400
    };

    private static HistoryItem ToHistoryItem(TransactionDocument document)
    {
        var kind = ParseTransactionKind(document.Kind);
        var occurredAt = DateTimeOffset.Parse(document.OccurredAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var source = document.PayerNumber is null ? null : new HistoryParty(document.PayerNumber, document.PayerName ?? string.Empty);
        var destination = document.RecipientNumber is null ? null : new HistoryParty(document.RecipientNumber, document.RecipientName ?? string.Empty);
        return new HistoryItem(document.TransactionId, kind, occurredAt,
            BigInteger.Parse(document.Amount, CultureInfo.InvariantCulture), source, destination,
            kind is TransactionKind.Payment or TransactionKind.Salary && document.IsReversed,
            document.OriginalTransactionId);
    }
}
