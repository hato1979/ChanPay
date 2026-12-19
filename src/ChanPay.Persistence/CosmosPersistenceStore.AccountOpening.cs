using System.Globalization;
using System.Net;
using System.Numerics;
using ChanPay.Application;
using ChanPay.Domain;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;

namespace ChanPay.Persistence;

public sealed partial class CosmosPersistenceStore
{
    public async Task<AccountOpeningReadResult> ReadAsync(AccountOpeningReadRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var eventDocument = await FindEventByIdAsync(request.EventId, cancellationToken).ConfigureAwait(false);
            var actor = await ReadOpeningActorAsync(request.ActorId, cancellationToken).ConfigureAwait(false);
            var counterResponse = await EnsureCounterAsync(cancellationToken).ConfigureAwait(false);
            var claimResponse = await ReadItemOrNullAsync<NameClaimDocument>(
                CosmosDocumentIds.NameClaim(request.EventId, request.NormalizedName), cancellationToken).ConfigureAwait(false);
            if (claimResponse is not null &&
                (claimResponse.Resource.EventId != request.EventId || claimResponse.Resource.NormalizedName != request.NormalizedName))
                return new AccountOpeningReadResult(AccountOpeningReadStatus.NameClaimHashCollision, null);

            var operationResponse = await ReadOperationAsync(request.ActorId, request.OperationKey, cancellationToken).ConfigureAwait(false);
            return new AccountOpeningReadResult(AccountOpeningReadStatus.Succeeded,
                new AccountOpeningSnapshot(
                    new AccountOpeningStoreEvent(eventDocument is not null, eventDocument?.Code),
                    actor,
                    new AccountOpeningCounter(counterResponse.Resource.NextAccountNumber, counterResponse.ETag),
                    claimResponse is not null,
                    ToOpeningDecision(operationResponse?.Resource)));
        }
        catch (CosmosException exception)
        {
            _logger.LogWarning(exception, "Cosmos account-opening read failed with HTTP {StatusCode}.", (int)exception.StatusCode);
            return new AccountOpeningReadResult(AccountOpeningReadStatus.TemporaryFailure, null);
        }
    }

    public async Task<AccountOpeningCommitResult> CommitAsync(AccountOpeningCommit commit, CancellationToken cancellationToken = default)
    {
        try
        {
            var eventDocument = await FindEventByIdAsync(commit.Event.EventId, cancellationToken).ConfigureAwait(false);
            if ((eventDocument is not null) != commit.Event.Exists)
                return new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null);

            var actor = commit.Actor is null
                ? null
                : await ReadOpeningActorDocumentAsync(commit.Actor.ActorId, cancellationToken).ConfigureAwait(false);
            if (!OpeningActorMatches(commit.Actor, actor))
                return new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null);

            var existingResponse = await ReadOperationAsync(commit.Operation.ActorId, commit.Operation.OperationKey, cancellationToken).ConfigureAwait(false);
            if (existingResponse is not null)
            {
                var existing = existingResponse.Resource;
                if (existing.DecisionType != nameof(AccountOpeningStoredDecision) || existing.RequestHash != commit.Operation.RequestHash)
                    return new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null);
                var existingDecision = ToOpeningDecision(existing);
                return new AccountOpeningCommitResult(AccountOpeningCommitStatus.Committed, existingDecision);
            }

            var now = _clock.GetUtcNow();
            var batch = _container.CreateTransactionalBatch(AppPartition);
            if (commit.Mutation is not null && commit.Rejection is null)
            {
                var conditions = commit.OpeningConditions;
                if (conditions is null)
                    return new AccountOpeningCommitResult(AccountOpeningCommitStatus.OutcomeUnknown, null);
                var counterResponse = await EnsureCounterAsync(cancellationToken).ConfigureAwait(false);
                if (counterResponse.ETag != conditions.CounterVersion ||
                    counterResponse.Resource.NextAccountNumber != conditions.ExpectedNextAccountNumber ||
                    commit.Mutation.NextCounterValue != conditions.ExpectedNextAccountNumber + 1 ||
                    commit.Mutation.Account.Number != conditions.ExpectedNextAccountNumber.ToString(CultureInfo.InvariantCulture))
                    return new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null);

                var claimId = CosmosDocumentIds.NameClaim(commit.Event.EventId, commit.Mutation.NameClaimValue);
                var claimResponse = await ReadItemOrNullAsync<NameClaimDocument>(claimId, cancellationToken).ConfigureAwait(false);
                if (claimResponse is not null)
                {
                    var claim = claimResponse.Resource;
                    if (claim.EventId != commit.Event.EventId || claim.NormalizedName != commit.Mutation.NameClaimValue)
                        return new AccountOpeningCommitResult(AccountOpeningCommitStatus.NameClaimHashCollision, null);
                    return new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null);
                }

                var opened = commit.Mutation.Account;
                var accountId = CosmosDocumentIds.Account(opened.Number);
                if (await ReadAccountAsync(opened.Number, cancellationToken).ConfigureAwait(false) is not null)
                    return new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null);

                var account = new AccountDocument(accountId, CosmosDocumentTypes.Account, CosmosDocumentTypes.Partition, 1,
                    commit.Event.EventId, opened.Number, Kind(opened.Kind), opened.Name,
                    opened.Balance.ToString(CultureInfo.InvariantCulture), opened.BankRole,
                    now.ToString("O", CultureInfo.InvariantCulture));
                var nameClaim = new NameClaimDocument(claimId, CosmosDocumentTypes.NameClaim,
                    CosmosDocumentTypes.Partition, 1, commit.Event.EventId, commit.Mutation.NameClaimValue, opened.Number);
                var history = commit.Mutation.OpeningHistory;
                var transaction = new TransactionDocument(CosmosDocumentIds.Transaction($"opening:{opened.Number}"),
                    CosmosDocumentTypes.Transaction, CosmosDocumentTypes.Partition, 1, commit.Event.EventId,
                    $"opening:{opened.Number}", TransactionKindName(history.Kind), DateTimeOffset.UnixEpoch.ToString("O", CultureInfo.InvariantCulture),
                    history.Amount.ToString(CultureInfo.InvariantCulture), [opened.Number], null, null, null,
                    opened.Number, Kind(opened.Kind), opened.Name,
                    [new TransactionChange(opened.Number, history.Amount.ToString(CultureInfo.InvariantCulture))], false, null, null);
                var updatedCounter = counterResponse.Resource with { NextAccountNumber = commit.Mutation.NextCounterValue };
                var decision = new AccountOpeningStoredDecision(commit.Operation.RequestHash,
                    AccountOpeningStoredDecisionKind.Succeeded, opened, null);
                var result = new
                {
                    number = opened.Number,
                    eventId = commit.Event.EventId,
                    kind = Kind(opened.Kind),
                    name = opened.Name,
                    balance = opened.Balance.ToString(CultureInfo.InvariantCulture),
                    bankRole = opened.BankRole
                };
                var operation = NewOperation(commit.Operation.ActorId, commit.Operation.OperationKey,
                    commit.Event.EventId, commit.Operation.RequestHash, nameof(AccountOpeningStoredDecision), decision,
                    commit.Operation.ActorId == "admin" ? OperationAccess.Admin : OperationAccess.Bank,
                    OperationState.Succeeded, 201, result, now);

                AddActorGuard(batch, actor, commit.Actor);
                batch.ReplaceItem(counterResponse.Resource.Id, updatedCounter,
                    new TransactionalBatchItemRequestOptions { IfMatchEtag = conditions.CounterVersion });
                batch.CreateItem(nameClaim);
                batch.CreateItem(account);
                batch.CreateItem(transaction);
                batch.CreateItem(operation);
                var outcome = await ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                return outcome switch
                {
                    BatchOutcome.Succeeded => new AccountOpeningCommitResult(AccountOpeningCommitStatus.Committed, decision),
                    BatchOutcome.ConditionFailed => new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null),
                    BatchOutcome.FailedBeforeCommit => new AccountOpeningCommitResult(AccountOpeningCommitStatus.FailedBeforeCommit, null),
                    _ => new AccountOpeningCommitResult(AccountOpeningCommitStatus.OutcomeUnknown, null)
                };
            }

            if (commit.Mutation is not null || commit.Rejection is null)
                return new AccountOpeningCommitResult(AccountOpeningCommitStatus.OutcomeUnknown, null);

            var rejected = new AccountOpeningStoredDecision(commit.Operation.RequestHash,
                AccountOpeningStoredDecisionKind.Rejected, null, commit.Rejection);
            var status = OpeningRejectionStatus(commit.Rejection.Value);
            var rejectedOperation = NewOperation(commit.Operation.ActorId, commit.Operation.OperationKey,
                commit.Event.EventId, commit.Operation.RequestHash, nameof(AccountOpeningStoredDecision), rejected,
                commit.Operation.ActorId == "admin" ? OperationAccess.Admin : OperationAccess.Bank,
                OperationState.Rejected, status, ErrorJson(ApiCode(commit.Rejection.Value)), now);
            AddActorGuard(batch, actor, commit.Actor);
            batch.CreateItem(rejectedOperation);
            var rejectedOutcome = await ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            return rejectedOutcome switch
            {
                BatchOutcome.Succeeded => new AccountOpeningCommitResult(AccountOpeningCommitStatus.Committed, rejected),
                BatchOutcome.ConditionFailed => new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null),
                BatchOutcome.FailedBeforeCommit => new AccountOpeningCommitResult(AccountOpeningCommitStatus.FailedBeforeCommit, null),
                _ => new AccountOpeningCommitResult(AccountOpeningCommitStatus.OutcomeUnknown, null)
            };
        }
        catch (CosmosException exception)
        {
            _logger.LogWarning(exception, "Cosmos account-opening commit failed with HTTP {StatusCode}.", (int)exception.StatusCode);
            return exception.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound
                ? new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null)
                : exception.StatusCode == HttpStatusCode.TooManyRequests
                    ? new AccountOpeningCommitResult(AccountOpeningCommitStatus.FailedBeforeCommit, null)
                    : new AccountOpeningCommitResult(AccountOpeningCommitStatus.OutcomeUnknown, null);
        }
    }

    private async Task<AccountOpeningStoreActor> ReadOpeningActorAsync(string actorId, CancellationToken cancellationToken)
    {
        var response = await ReadOpeningActorDocumentAsync(actorId, cancellationToken).ConfigureAwait(false);
        return response is null
            ? new AccountOpeningStoreActor(false, null, null, false, null)
            : new AccountOpeningStoreActor(true, response.Resource.EventId, response.Resource.Number,
                response.Resource.BankRole, response.ETag);
    }

    private async Task<ItemResponse<AccountDocument>?> ReadOpeningActorDocumentAsync(string actorId, CancellationToken cancellationToken)
    {
        if (actorId == "admin")
            return null;
        var separator = actorId.LastIndexOf(':');
        if (separator <= 0 || separator == actorId.Length - 1)
            return null;
        var number = actorId[(separator + 1)..];
        var response = await ReadAccountAsync(number, cancellationToken).ConfigureAwait(false);
        return response is not null && actorId == $"{response.Resource.EventId}:{response.Resource.Number}" ? response : null;
    }

    private static bool OpeningActorMatches(AccountOpeningExpectedActor? expected, ItemResponse<AccountDocument>? actual)
    {
        if (expected is null)
            return true;
        if (actual is null)
            return !expected.Exists && expected.EventId is null && expected.AccountNumber is null && !expected.IsAuthorizedBankEmployee && expected.Version is null;
        var account = actual.Resource;
        return expected.Exists && expected.EventId == account.EventId && expected.AccountNumber == account.Number &&
            expected.IsAuthorizedBankEmployee == account.BankRole && expected.Version == actual.ETag;
    }

    private static void AddActorGuard(TransactionalBatch batch, ItemResponse<AccountDocument>? actor,
        AccountOpeningExpectedActor? expected)
    {
        if (expected is null || actor is null)
            return;
        batch.ReplaceItem(actor.Resource.Id, actor.Resource,
            new TransactionalBatchItemRequestOptions { IfMatchEtag = expected.Version });
    }

    private static AccountOpeningStoredDecision? ToOpeningDecision(OperationDocument? operation)
    {
        if (operation is null)
            return null;
        if (operation.DecisionType != nameof(AccountOpeningStoredDecision))
            return new AccountOpeningStoredDecision($"conflict:{operation.RequestHash}",
                AccountOpeningStoredDecisionKind.Rejected, null, AccountOpeningErrorCode.IdempotencyConflict);
        return System.Text.Json.JsonSerializer.Deserialize<AccountOpeningStoredDecision>(operation.DecisionJson,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
    }

    private static int OpeningRejectionStatus(AccountOpeningErrorCode error) => error switch
    {
        AccountOpeningErrorCode.DuplicateName or AccountOpeningErrorCode.AccountNumbersExhausted or AccountOpeningErrorCode.IdempotencyConflict => 409,
        AccountOpeningErrorCode.Forbidden => 403,
        AccountOpeningErrorCode.EventNotFound => 404,
        AccountOpeningErrorCode.TemporaryFailure or AccountOpeningErrorCode.ReadUnavailable or AccountOpeningErrorCode.CommitOutcomeUnknown => 503,
        _ => 400
    };
}
