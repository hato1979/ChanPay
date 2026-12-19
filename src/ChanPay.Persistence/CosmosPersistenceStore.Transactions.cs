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
    public async Task<TransactionApplicationReadResult> ReadAsync(TransactionApplicationReadRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var accountNumbers = request.AccountNumbers.ToHashSet(StringComparer.Ordinal);
            ItemResponse<TransactionDocument>? originalResponse = null;
            if (request.OriginalTransactionId is not null)
            {
                originalResponse = await ReadTransactionAsync(request.OriginalTransactionId, cancellationToken).ConfigureAwait(false);
                if (originalResponse is not null)
                {
                    var original = originalResponse.Resource;
                    if (original.PayerNumber is not null) accountNumbers.Add(original.PayerNumber);
                    if (original.RecipientNumber is not null) accountNumbers.Add(original.RecipientNumber);
                }
            }

            var accounts = new List<TransactionApplicationStoreAccount>();
            foreach (var number in accountNumbers)
            {
                var response = await ReadAccountAsync(number, cancellationToken).ConfigureAwait(false);
                if (response is not null)
                {
                    var document = response.Resource;
                    var state = new AccountState(document.EventId, document.Number, ParseKind(document.Kind),
                        BigInteger.Parse(document.Balance, CultureInfo.InvariantCulture));
                    accounts.Add(new TransactionApplicationStoreAccount(state, response.ETag));
                }
            }

            var actor = await ReadTransactionActorAsync(request.ActorId, cancellationToken).ConfigureAwait(false);
            var operationResponse = await ReadOperationAsync(request.ActorId, request.OperationKey, cancellationToken).ConfigureAwait(false);
            var originalStored = originalResponse is null
                ? null
                : new TransactionApplicationStoreTransaction(ToOriginal(originalResponse.Resource), originalResponse.ETag);
            return new TransactionApplicationReadResult(TransactionApplicationReadStatus.Succeeded,
                new TransactionApplicationSnapshot(actor, accounts, originalStored, originalResponse is not null,
                    ToTransactionDecision(operationResponse?.Resource)));
        }
        catch (CosmosException exception)
        {
            _logger.LogWarning(exception, "Cosmos transaction read failed with HTTP {StatusCode}.", (int)exception.StatusCode);
            return new TransactionApplicationReadResult(TransactionApplicationReadStatus.TemporaryFailure, null);
        }
    }

    public async Task<TransactionApplicationCommitResult> CommitAsync(TransactionApplicationCommit commit, CancellationToken cancellationToken = default)
    {
        try
        {
            var expectedAccounts = new Dictionary<string, (TransactionApplicationExpectedAccount Expected, ItemResponse<AccountDocument>? Actual)>(StringComparer.Ordinal);
            foreach (var expected in commit.Accounts)
            {
                var response = await ReadAccountAsync(expected.AccountNumber, cancellationToken).ConfigureAwait(false);
                if (!TransactionAccountMatches(expected, response))
                    return new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.ConditionFailed, null);
                expectedAccounts.Add(expected.AccountNumber, (expected, response));
            }

            ItemResponse<AccountDocument>? actorResponse = null;
            if (commit.Actor is not null)
            {
                actorResponse = await ReadTransactionActorDocumentAsync(commit.Actor.ActorId, cancellationToken).ConfigureAwait(false);
                if (!TransactionActorMatches(commit.Actor, actorResponse))
                    return new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.ConditionFailed, null);
            }

            ItemResponse<TransactionDocument>? originalResponse = null;
            if (commit.OriginalTransaction is not null)
            {
                originalResponse = await ReadTransactionAsync(commit.OriginalTransaction.TransactionId, cancellationToken).ConfigureAwait(false);
                if (!TransactionMatches(commit.OriginalTransaction, originalResponse))
                    return new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.ConditionFailed, null);
            }

            var existingResponse = await ReadOperationAsync(commit.Operation.ActorId, commit.Operation.OperationKey, cancellationToken).ConfigureAwait(false);
            if (existingResponse is not null)
            {
                var existing = existingResponse.Resource;
                if (existing.DecisionType != nameof(TransactionApplicationStoredDecision) || existing.RequestHash != commit.Operation.RequestHash)
                    return new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.ConditionFailed, null);
                return new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.Committed, ToTransactionDecision(existing));
            }

            var now = _clock.GetUtcNow();
            var batch = _container.CreateTransactionalBatch(AppPartition);
            var mutation = commit.Mutation;
            if (mutation is not null && commit.Rejection is null)
            {
                var replacementNumbers = mutation.ReplacementAccounts.Select(account => account.Number).ToHashSet(StringComparer.Ordinal);
                if (replacementNumbers.Count != mutation.ReplacementAccounts.Count ||
                    mutation.ReplacementAccounts.Any(account => !expectedAccounts.ContainsKey(account.Number) || expectedAccounts[account.Number].Actual is null) ||
                    mutation.History.EventId != commit.Accounts.FirstOrDefault()?.EventId && commit.Accounts.Count > 0)
                    return new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.OutcomeUnknown, null);

                foreach (var replacement in mutation.ReplacementAccounts)
                {
                    var current = expectedAccounts[replacement.Number].Actual!.Resource;
                    if (current.EventId != replacement.EventId || current.Kind != Kind(replacement.Kind))
                        return new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.ConditionFailed, null);
                    var updated = current with { Balance = replacement.Balance.ToString(CultureInfo.InvariantCulture) };
                    batch.ReplaceItem(current.Id, updated,
                        new TransactionalBatchItemRequestOptions { IfMatchEtag = expectedAccounts[replacement.Number].Actual!.ETag });
                }

                if (mutation.ReversedOriginal is not null)
                {
                    if (originalResponse is null || mutation.ReversedOriginalVersion != originalResponse.ETag ||
                        mutation.ReversedOriginal.Id != originalResponse.Resource.TransactionId)
                        return new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.ConditionFailed, null);
                    batch.ReplaceItem(originalResponse.Resource.Id, originalResponse.Resource with { IsReversed = true },
                        new TransactionalBatchItemRequestOptions { IfMatchEtag = mutation.ReversedOriginalVersion });
                }

                AddUnchangedActorGuard(batch, actorResponse, commit.Actor, replacementNumbers);
                var payerName = mutation.History.Payer is null ? null : expectedAccounts.GetValueOrDefault(mutation.History.Payer.Value.Number).Actual?.Resource.Name;
                var recipientName = mutation.History.Recipient is null ? null : expectedAccounts.GetValueOrDefault(mutation.History.Recipient.Value.Number).Actual?.Resource.Name;
                if (mutation.History.Payer is not null && payerName is null || mutation.History.Recipient is not null && recipientName is null)
                    return new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.ConditionFailed, null);

                var transaction = ToDocument(mutation.History, payerName, recipientName);
                batch.CreateItem(transaction);
                var decision = new TransactionApplicationStoredDecision(commit.Operation.RequestHash,
                    TransactionApplicationStoredDecisionKind.Succeeded, mutation.History.Id, null);
                var operationResult = BuildTransactionResult(mutation, payerName, recipientName);
                var eventId = mutation.History.EventId;
                var operation = NewOperation(commit.Operation.ActorId, commit.Operation.OperationKey, eventId,
                    commit.Operation.RequestHash, nameof(TransactionApplicationStoredDecision), decision,
                    TransactionAccess(commit.Operation.ActorId, actorResponse), OperationState.Succeeded, 201,
                    operationResult, now);
                batch.CreateItem(operation);
                var outcome = await ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                return ToTransactionCommitResult(outcome, decision);
            }

            if (mutation is not null || commit.Rejection is null)
                return new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.OutcomeUnknown, null);

            AddUnchangedAccountGuards(batch, expectedAccounts, new HashSet<string>(StringComparer.Ordinal));
            AddUnchangedActorGuard(batch, actorResponse, commit.Actor, new HashSet<string>(StringComparer.Ordinal));
            if (originalResponse is not null && commit.OriginalTransaction is not null)
                batch.ReplaceItem(originalResponse.Resource.Id, originalResponse.Resource,
                    new TransactionalBatchItemRequestOptions { IfMatchEtag = commit.OriginalTransaction.Version });
            var rejected = new TransactionApplicationStoredDecision(commit.Operation.RequestHash,
                TransactionApplicationStoredDecisionKind.Rejected, null, commit.Rejection);
            var rejectionStatus = TransactionRejectionStatus(commit.Rejection.Value);
            var eventIdForRejection = commit.Actor?.EventId ?? commit.Accounts.FirstOrDefault()?.EventId ?? originalResponse?.Resource.EventId;
            var rejectedOperation = NewOperation(commit.Operation.ActorId, commit.Operation.OperationKey,
                eventIdForRejection, commit.Operation.RequestHash, nameof(TransactionApplicationStoredDecision), rejected,
                TransactionAccess(commit.Operation.ActorId, actorResponse), OperationState.Rejected, rejectionStatus,
                ErrorJson(ApiCode(commit.Rejection.Value)), now);
            batch.CreateItem(rejectedOperation);
            var rejectedOutcome = await ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            return ToTransactionCommitResult(rejectedOutcome, rejected);
        }
        catch (CosmosException exception)
        {
            _logger.LogWarning(exception, "Cosmos transaction commit failed with HTTP {StatusCode}.", (int)exception.StatusCode);
            return exception.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound
                ? new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.ConditionFailed, null)
                : exception.StatusCode == HttpStatusCode.TooManyRequests
                    ? new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.FailedBeforeCommit, null)
                    : new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.OutcomeUnknown, null);
        }
    }

    private async Task<TransactionApplicationStoreActor> ReadTransactionActorAsync(string actorId, CancellationToken cancellationToken)
    {
        var response = await ReadTransactionActorDocumentAsync(actorId, cancellationToken).ConfigureAwait(false);
        if (response is null)
            return new TransactionApplicationStoreActor(false, null, null, TransactionApplicationActorPermission.Other, null);
        var account = response.Resource;
        var permission = account.BankRole
            ? TransactionApplicationActorPermission.AuthorizedBankEmployee
            : account.Kind == "business" ? TransactionApplicationActorPermission.Store : TransactionApplicationActorPermission.Other;
        return new TransactionApplicationStoreActor(true, account.EventId, account.Number, permission, response.ETag);
    }

    private async Task<ItemResponse<AccountDocument>?> ReadTransactionActorDocumentAsync(string actorId, CancellationToken cancellationToken)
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

    private static bool TransactionActorMatches(TransactionApplicationExpectedActor expected, ItemResponse<AccountDocument>? actual)
    {
        if (actual is null)
            return !expected.MustExist && expected.EventId is null && expected.AccountNumber is null &&
                expected.Permission == TransactionApplicationActorPermission.Other && expected.Version is null;
        var permission = actual.Resource.BankRole
            ? TransactionApplicationActorPermission.AuthorizedBankEmployee
            : actual.Resource.Kind == "business" ? TransactionApplicationActorPermission.Store : TransactionApplicationActorPermission.Other;
        return expected.MustExist && expected.EventId == actual.Resource.EventId && expected.AccountNumber == actual.Resource.Number &&
            expected.Permission == permission && expected.Version == actual.ETag;
    }

    private static bool TransactionAccountMatches(TransactionApplicationExpectedAccount expected, ItemResponse<AccountDocument>? actual) =>
        actual is null
            ? !expected.MustExist && expected.Version is null
            : expected.MustExist && expected.EventId == actual.Resource.EventId && expected.Version == actual.ETag;

    private static bool TransactionMatches(TransactionApplicationExpectedTransaction expected, ItemResponse<TransactionDocument>? actual) =>
        actual is null
            ? !expected.MustExist && expected.Version is null
            : expected.MustExist && expected.Version == actual.ETag;

    private static void AddUnchangedActorGuard(TransactionalBatch batch, ItemResponse<AccountDocument>? actor,
        TransactionApplicationExpectedActor? expected, HashSet<string> changedNumbers)
    {
        if (expected is null || actor is null || changedNumbers.Contains(actor.Resource.Number))
            return;
        batch.ReplaceItem(actor.Resource.Id, actor.Resource,
            new TransactionalBatchItemRequestOptions { IfMatchEtag = expected.Version });
    }

    private static void AddUnchangedAccountGuards(TransactionalBatch batch,
        Dictionary<string, (TransactionApplicationExpectedAccount Expected, ItemResponse<AccountDocument>? Actual)> accounts,
        HashSet<string> changedNumbers)
    {
        foreach (var (number, item) in accounts)
        {
            if (item.Actual is null || changedNumbers.Contains(number))
                continue;
            batch.ReplaceItem(item.Actual.Resource.Id, item.Actual.Resource,
                new TransactionalBatchItemRequestOptions { IfMatchEtag = item.Expected.Version });
        }
    }

    private OperationAccess TransactionAccess(string actorId, ItemResponse<AccountDocument>? actor) => actorId == "admin"
        ? OperationAccess.Admin
        : actor?.Resource.Kind == "business" ? OperationAccess.Store : OperationAccess.Bank;

    private static object BuildTransactionResult(TransactionApplicationMutation mutation, string? sourceName, string? destinationName)
    {
        var history = mutation.History;
        var amount = history.Amount.ToString();
        return history.Kind switch
        {
            TransactionKind.Payment or TransactionKind.Salary => new
            {
                transactionId = history.Id,
                amount,
                source = new { number = history.Payer!.Value.Number, name = sourceName! },
                destination = new { number = history.Recipient!.Value.Number, name = destinationName! }
            },
            TransactionKind.Deposit or TransactionKind.Withdrawal => new
            {
                transactionId = history.Id,
                number = mutation.ReplacementAccounts.Single().Number,
                kind = TransactionKindName(history.Kind),
                amount,
                balance = mutation.ReplacementAccounts.Single().Balance.ToString(CultureInfo.InvariantCulture)
            },
            TransactionKind.Reversal => new
            {
                transactionId = history.Id,
                originalTransactionId = history.OriginalTransactionId,
                amount
            },
            _ => throw new InvalidOperationException("Opening history is not an applied transaction operation.")
        };
    }

    private static TransactionApplicationStoredDecision? ToTransactionDecision(OperationDocument? operation)
    {
        if (operation is null)
            return null;
        if (operation.DecisionType != nameof(TransactionApplicationStoredDecision))
            return new TransactionApplicationStoredDecision($"conflict:{operation.RequestHash}",
                TransactionApplicationStoredDecisionKind.Rejected, null, TransactionApplicationErrorCode.IdempotencyConflict);
        return System.Text.Json.JsonSerializer.Deserialize<TransactionApplicationStoredDecision>(operation.DecisionJson,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
    }

    private static int TransactionRejectionStatus(TransactionApplicationErrorCode error) => error switch
    {
        TransactionApplicationErrorCode.Forbidden => 403,
        TransactionApplicationErrorCode.AccountNotFound or TransactionApplicationErrorCode.OriginalTransactionNotFound => 404,
        TransactionApplicationErrorCode.EventMismatch or TransactionApplicationErrorCode.InsufficientFunds or
            TransactionApplicationErrorCode.ReversalNotAllowed or TransactionApplicationErrorCode.AlreadyReversed or
            TransactionApplicationErrorCode.IdempotencyConflict => 409,
        TransactionApplicationErrorCode.ReadUnavailable or TransactionApplicationErrorCode.CommitOutcomeUnknown or
            TransactionApplicationErrorCode.TemporaryFailure => 503,
        _ => 400
    };

    private static TransactionApplicationCommitResult ToTransactionCommitResult(BatchOutcome outcome,
        TransactionApplicationStoredDecision decision) => outcome switch
    {
        BatchOutcome.Succeeded => new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.Committed, decision),
        BatchOutcome.ConditionFailed => new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.ConditionFailed, null),
        BatchOutcome.FailedBeforeCommit => new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.FailedBeforeCommit, null),
        _ => new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.OutcomeUnknown, null)
    };
}
