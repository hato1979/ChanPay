using System.Globalization;
using System.Net;
using ChanPay.Application;
using Microsoft.Azure.Cosmos;

namespace ChanPay.Persistence;

public sealed partial class CosmosPersistenceStore
{
    public async Task<EventCreationResult> CreateAsync(EventCreationRequest request, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var existingResponse = await ReadOperationAsync(request.ActorId, request.OperationKey.ToString("D"), cancellationToken).ConfigureAwait(false);
            if (existingResponse is not null)
            {
                var existing = existingResponse.Resource;
                if (existing.DecisionType != nameof(EventCreationResult) || existing.RequestHash != request.RequestHash)
                    return new EventCreationResult(EventCreationStatus.IdempotencyConflict);
                return (await ReadDecisionAsync<EventCreationResult>(existing, nameof(EventCreationResult), cancellationToken).ConfigureAwait(false)
                    ?? new EventCreationResult(EventCreationStatus.OutcomeUnknown)) with { Replayed = true };
            }

            var existingEvent = await FindEventByCodeAsync(request.Code, cancellationToken).ConfigureAwait(false);
            EventCreationResult result;
            if (existingEvent is not null)
            {
                result = new EventCreationResult(EventCreationStatus.DuplicateCode);
            }
            else
            {
                result = new EventCreationResult(EventCreationStatus.Created,
                    new CreatedEvent(request.ProposedEventId, request.Code));
            }

            var now = _clock.GetUtcNow();
            var responseBody = result.Status == EventCreationStatus.Created
                ? (object)new { eventId = result.Event!.EventId, code = result.Event.Code }
                : ErrorJson("DUPLICATE_EVENT", "このイベントコードはすでに使われています。");
            var operation = NewOperation(request.ActorId, request.OperationKey.ToString("D"),
                result.Event?.EventId ?? existingEvent?.EventId, request.RequestHash, nameof(EventCreationResult), result,
                OperationAccess.Admin,
                result.Status == EventCreationStatus.Created ? OperationState.Succeeded : OperationState.Rejected,
                result.Status == EventCreationStatus.Created ? 201 : 409, responseBody, now);
            var batch = _container.CreateTransactionalBatch(AppPartition);
            if (result.Event is not null)
            {
                var document = new EventDocument(CosmosDocumentIds.Event(request.Code), CosmosDocumentTypes.Event,
                    CosmosDocumentTypes.Partition, 1, result.Event.EventId, result.Event.Code,
                    now.ToString("O", CultureInfo.InvariantCulture));
                batch.CreateItem(document);
            }
            batch.CreateItem(operation);
            var outcome = await ExecuteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
            if (outcome == BatchOutcome.Succeeded)
                return result;
            if (outcome == BatchOutcome.OutcomeUnknown || outcome == BatchOutcome.FailedBeforeCommit)
                return new EventCreationResult(EventCreationStatus.OutcomeUnknown);
        }

        return new EventCreationResult(EventCreationStatus.OutcomeUnknown);
    }

    public async Task<EventQueryResult> GetPageAsync(string actorId, int pageSize, string? cursor, CancellationToken cancellationToken)
    {
        string? continuation;
        try
        {
            continuation = await ResolveContinuationAsync(cursor, actorId, null, null, null, null, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidCursorException)
        {
            return new EventQueryResult(EventQueryStatus.InvalidCursor);
        }

        var query = new QueryDefinition("SELECT * FROM c WHERE c.type = @type ORDER BY c.code")
            .WithParameter("@type", CosmosDocumentTypes.Event);
        var page = await ReadPageAsync<EventDocument>(query, continuation, pageSize, cancellationToken).ConfigureAwait(false);
        var next = await CreateCursorAsync(page.ContinuationToken, actorId, null, null, null, null, cancellationToken).ConfigureAwait(false);
        return new EventQueryResult(EventQueryStatus.Success,
            new EventPage(page.Items.Select(item => new CreatedEvent(item.EventId, item.Code)).ToArray(), next));
    }

    public async Task<CreatedEvent?> GetByIdAsync(string eventId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(eventId))
            return null;
        var document = await FindEventByIdAsync(eventId, cancellationToken).ConfigureAwait(false);
        return document is null ? null : new CreatedEvent(document.EventId, document.Code);
    }

    public async Task<SessionAccount?> FindAccountAsync(string normalizedEventCode, string normalizedName, CancellationToken cancellationToken)
    {
        var eventDocument = await FindEventByCodeAsync(normalizedEventCode, cancellationToken).ConfigureAwait(false);
        if (eventDocument is null)
            return null;

        var claimResponse = await ReadItemOrNullAsync<NameClaimDocument>(
            CosmosDocumentIds.NameClaim(eventDocument.EventId, normalizedName), cancellationToken).ConfigureAwait(false);
        if (claimResponse is null)
            return null;
        var claim = claimResponse.Resource;
        if (claim.EventId != eventDocument.EventId || claim.NormalizedName != normalizedName)
            throw new InvalidOperationException("Account-name hash collision detected in Cosmos DB.");

        var accountResponse = await ReadAccountAsync(claim.Number, cancellationToken).ConfigureAwait(false);
        if (accountResponse is null || accountResponse.Resource.EventId != eventDocument.EventId || accountResponse.Resource.Name != normalizedName)
            throw new InvalidOperationException("Name claim does not match its account document.");
        return ToSessionAccount(accountResponse.Resource);
    }

    public async Task<SessionAccount?> GetAccountAsync(string number, CancellationToken cancellationToken)
    {
        var response = await ReadAccountAsync(number, cancellationToken).ConfigureAwait(false);
        return response is null ? null : ToSessionAccount(response.Resource);
    }

    public async Task<bool> TryCreateAsync(string tokenHash, StoredSession session, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var ttl = (int)Math.Ceiling((session.ExpiresAt - now).TotalSeconds);
        if (ttl <= 0)
            return false;
        var document = new SessionDocument(CosmosDocumentIds.Session(tokenHash), CosmosDocumentTypes.Session,
            CosmosDocumentTypes.Partition, 1, session.Kind.ToString().ToLowerInvariant(), session.EventId,
            session.Number, session.ExpiresAt.ToString("O", CultureInfo.InvariantCulture), ttl);
        try
        {
            await _container.CreateItemAsync(document, AppPartition, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
        {
            return false;
        }
    }

    async Task<StoredSession?> ISessionStore.GetAsync(string tokenHash, CancellationToken cancellationToken)
    {
        var response = await ReadItemOrNullAsync<SessionDocument>(CosmosDocumentIds.Session(tokenHash), cancellationToken).ConfigureAwait(false);
        var document = response?.Resource;
        if (document is null)
            return null;
        if (!Enum.TryParse<SessionPrincipalKind>(document.Kind, ignoreCase: true, out var kind) ||
            !DateTimeOffset.TryParse(document.ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt))
            throw new InvalidOperationException("Invalid session document in Cosmos DB.");
        return new StoredSession(kind, document.EventId, document.Number, expiresAt);
    }

    public async Task DeleteAsync(string tokenHash, CancellationToken cancellationToken)
    {
        try
        {
            await _container.DeleteItemAsync<SessionDocument>(CosmosDocumentIds.Session(tokenHash), AppPartition,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }
    }
}
