using System.Numerics;
using System.Text.Json;
using ChanPay.Domain;

namespace ChanPay.Application.Tests;

/// <summary>
/// Test-only in-memory integration store. A single lock makes every mutation atomic in this fake;
/// this intentionally does not prove Cosmos DB transaction, optimistic-concurrency, or ETag behavior.
/// </summary>
internal sealed class ServiceIntegrationStore :
    IEventCreationStore,
    ISessionStore,
    IAccountOpeningStore,
    ITransactionApplicationStore,
    IBankRoleStore,
    IHistoryQueryStore,
    IAccountQueryStore,
    IOperationQueryStore
{
    private readonly object _sync = new();
    private readonly Dictionary<string, EventDocument> _events = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _eventIdsByCode = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AccountDocument> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<(string EventId, string Name), string> _names = [];
    private readonly Dictionary<string, StoredSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<(string ActorId, string OperationKey), StoredOperation> _operations = [];
    private readonly Dictionary<string, HistoryCursorState> _historyCursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AccountCursorState> _accountCursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TransactionDocument> _transactions = new(StringComparer.Ordinal);
    private readonly List<OpeningRecord> _openingHistory = [];
    private readonly List<TransactionApplicationHistoryEntry> _transactionHistory = [];
    private int _nextAccountNumber = AccountOpeningCalculator.FirstAccountNumber;
    private string _counterVersion = "counter-1";

    public AccountState Account(string number)
    {
        lock (_sync)
        {
            return _accounts[number].State;
        }
    }

    public bool BankRole(string number)
    {
        lock (_sync)
        {
            return _accounts[number].BankRole;
        }
    }

    public IReadOnlyList<IntegrationHistoryEntry> HistoryFor(string accountNumber)
    {
        lock (_sync)
        {
            var opening = _openingHistory
                .Where(item => item.AccountNumber == accountNumber)
                .Select(item => new IntegrationHistoryEntry(
                    item.Kind,
                    item.Amount,
                    item.AccountNumber,
                    null,
                    null));
            var transactions = _transactionHistory
                .Where(item => item.Payer?.Number == accountNumber || item.Recipient?.Number == accountNumber)
                .Select(item => new IntegrationHistoryEntry(
                    item.Kind,
                    item.Amount.Value,
                    item.Payer?.Number,
                    item.Recipient?.Number,
                    item.OriginalTransactionId));
            return opening.Concat(transactions).ToArray();
        }
    }

    public Task<EventCreationResult> CreateAsync(
        EventCreationRequest request,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            var operationId = (request.ActorId, request.OperationKey.ToString("D"));
            if (_operations.TryGetValue(operationId, out var existing))
            {
                if (existing.Kind != StoredOperationKind.EventCreation ||
                    !existing.RequestHash.Equals(request.RequestHash, StringComparison.Ordinal))
                {
                    return Task.FromResult(new EventCreationResult(EventCreationStatus.IdempotencyConflict));
                }

                return Task.FromResult(((EventCreationResult)existing.Decision) with { Replayed = true });
            }

            EventCreationResult result;
            if (_eventIdsByCode.TryGetValue(request.Code, out var existingEventId))
            {
                var existingCode = _events[existingEventId].Code;
                if (!existingCode.Equals(request.Code, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Event code hash collision in integration store.");
                }
                result = new EventCreationResult(EventCreationStatus.DuplicateCode);
            }
            else
            {
                if (_events.ContainsKey(request.ProposedEventId))
                {
                    throw new InvalidOperationException("Proposed event ID collision in integration store.");
                }

                var created = new CreatedEvent(request.ProposedEventId, request.Code);
                _events.Add(created.EventId, new EventDocument(created.Code));
                _eventIdsByCode.Add(created.Code, created.EventId);
                result = new EventCreationResult(EventCreationStatus.Created, created);
            }

            _operations.Add(operationId, new StoredOperation(
                StoredOperationKind.EventCreation,
                request.RequestHash,
                result,
                OperationMetadata(
                    request.ActorId,
                    result.Event?.EventId ?? _eventIdsByCode.GetValueOrDefault(request.Code),
                    OperationAccess.Admin,
                    result.Status == EventCreationStatus.Created,
                    result.Status == EventCreationStatus.Created ? 201 : 409,
                    result.Status == EventCreationStatus.Created
                        ? new { eventId = result.Event!.EventId, code = result.Event.Code }
                        : ErrorJson(result.Status.ToString()))));
            return Task.FromResult(result);
        }
    }

    public Task<SessionAccount?> FindAccountAsync(
        string normalizedEventCode,
        string normalizedName,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (!_eventIdsByCode.TryGetValue(normalizedEventCode, out var eventId) ||
                !_names.TryGetValue((eventId, normalizedName), out var number))
            {
                return Task.FromResult<SessionAccount?>(null);
            }

            var account = _accounts[number];
            return Task.FromResult<SessionAccount?>(new SessionAccount(
                eventId,
                number,
                account.State.Kind,
                account.BankRole));
        }
    }

    public Task<SessionAccount?> GetAccountAsync(string number, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            return Task.FromResult(_accounts.TryGetValue(number, out var account)
                ? new SessionAccount(
                    account.State.EventId,
                    number,
                    account.State.Kind,
                    account.BankRole)
                : null);
        }
    }

    public Task<bool> TryCreateAsync(
        string tokenHash,
        StoredSession session,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            return Task.FromResult(_sessions.TryAdd(tokenHash, session));
        }
    }

    public Task<StoredSession?> GetAsync(string tokenHash, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            return Task.FromResult(_sessions.GetValueOrDefault(tokenHash));
        }
    }

    public Task DeleteAsync(string tokenHash, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            _sessions.Remove(tokenHash);
            return Task.CompletedTask;
        }
    }

    public Task<AccountOpeningReadResult> ReadAsync(
        AccountOpeningReadRequest request,
        CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            var hasEvent = _events.TryGetValue(request.EventId, out var eventDocument);
            var actor = FindAccountActor(request.ActorId);
            _operations.TryGetValue((request.ActorId, request.OperationKey), out var storedOperation);

            return Task.FromResult(new AccountOpeningReadResult(
                AccountOpeningReadStatus.Succeeded,
                new AccountOpeningSnapshot(
                    new AccountOpeningStoreEvent(hasEvent, eventDocument?.Code),
                    actor.Exists
                        ? new AccountOpeningStoreActor(
                            true,
                            actor.EventId,
                            actor.Number,
                            actor.BankRole,
                            actor.Version)
                        : new AccountOpeningStoreActor(false, null, null, false, null),
                    new AccountOpeningCounter(_nextAccountNumber, _counterVersion),
                    _names.ContainsKey((request.EventId, request.NormalizedName)),
                    ToOpeningDecision(storedOperation))));
        }
    }

    public Task<BankRoleSnapshot?> ReadAsync(
        BankRoleRead request,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            var actor = request.ActorNumber is null
                ? null
                : BankRoleAccount(request.ActorNumber);
            var target = BankRoleAccount(request.TargetNumber);
            _operations.TryGetValue(
                (request.ActorId, request.OperationKey.ToString("D")),
                out var operation);
            return Task.FromResult<BankRoleSnapshot?>(new BankRoleSnapshot(
                actor,
                target,
                ToBankRoleDecision(operation)));
        }
    }

    public Task<BankRoleCommit> CommitAsync(
        BankRoleWrite request,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (request.Read.ActorNumber is not null &&
                    BankRoleAccount(request.Read.ActorNumber) != request.Actor ||
                BankRoleAccount(request.Read.TargetNumber) != request.Target)
            {
                return Task.FromResult(new BankRoleCommit(
                    BankRoleCommitStatus.ConditionFailed,
                    null));
            }

            var operationId = (
                request.Read.ActorId,
                request.Read.OperationKey.ToString("D"));
            if (_operations.TryGetValue(operationId, out var existing))
            {
                var decision = existing.Kind == StoredOperationKind.BankRole
                    ? (BankRoleDecision)existing.Decision
                    : new BankRoleDecision(
                        existing.RequestHash,
                        null,
                        BankRoleError.IdempotencyConflict);
                return Task.FromResult(new BankRoleCommit(
                    BankRoleCommitStatus.Committed,
                    decision));
            }

            var created = new BankRoleDecision(
                request.RequestHash,
                request.Enabled,
                request.Rejection);
            if (request.Enabled is not null)
            {
                var target = request.Target
                    ?? throw new InvalidOperationException("A successful bank-role update requires a target.");
                var current = _accounts[target.Number];
                _accounts[target.Number] = current with
                {
                    BankRole = request.Enabled.Value,
                    Version = NewVersion()
                };
            }

            _operations.Add(operationId, new StoredOperation(
                StoredOperationKind.BankRole,
                request.RequestHash,
                created,
                OperationMetadata(
                    request.Read.ActorId,
                    request.Read.EventId,
                    request.Read.ActorId == "admin" ? OperationAccess.Admin : OperationAccess.Bank,
                    created.Error is null,
                    created.Error is null ? 200 : RejectionStatus(created.Error.Value),
                    created.Error is null
                        ? new { number = request.Read.TargetNumber, bankRole = created.Enabled }
                        : ErrorJson(created.Error.Value.ToString()))));
            return Task.FromResult(new BankRoleCommit(
                BankRoleCommitStatus.Committed,
                created));
        }
    }

    public Task<AccountOpeningCommitResult> CommitAsync(
        AccountOpeningCommit commit,
        CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (_events.ContainsKey(commit.Event.EventId) != commit.Event.Exists ||
                !AccountOpeningActorMatches(commit.Actor))
            {
                return Task.FromResult(new AccountOpeningCommitResult(
                    AccountOpeningCommitStatus.ConditionFailed,
                    null));
            }

            var operationId = (commit.Operation.ActorId, commit.Operation.OperationKey);
            if (_operations.TryGetValue(operationId, out var existing))
            {
                return Task.FromResult(existing.Kind == StoredOperationKind.AccountOpening &&
                    existing.RequestHash.Equals(commit.Operation.RequestHash, StringComparison.Ordinal)
                        ? new AccountOpeningCommitResult(
                            AccountOpeningCommitStatus.Committed,
                            (AccountOpeningStoredDecision)existing.Decision)
                        : new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null));
            }

            AccountOpeningStoredDecision decision;
            if (commit.Mutation is not null && commit.Rejection is null)
            {
                if (commit.OpeningConditions is null ||
                    commit.OpeningConditions.CounterVersion != _counterVersion ||
                    commit.OpeningConditions.ExpectedNextAccountNumber != _nextAccountNumber ||
                    !commit.OpeningConditions.NameClaimMustBeAbsent ||
                    _names.ContainsKey((commit.Event.EventId, commit.Mutation.NameClaimValue)) ||
                    commit.Mutation.NextCounterValue != _nextAccountNumber + 1 ||
                    commit.Mutation.Account.Number != _nextAccountNumber.ToString())
                {
                    return Task.FromResult(new AccountOpeningCommitResult(
                        AccountOpeningCommitStatus.ConditionFailed,
                        null));
                }

                var opened = commit.Mutation.Account;
                var accountState = new AccountState(
                    commit.Event.EventId,
                    opened.Number,
                    opened.Kind,
                    opened.Balance);
                var account = new AccountDocument(
                    accountState,
                    opened.BankRole,
                    NewVersion());
                _accounts.Add(opened.Number, account);
                _names.Add((commit.Event.EventId, commit.Mutation.NameClaimValue), opened.Number);
                _openingHistory.Add(new OpeningRecord(
                    commit.Event.EventId,
                    opened.Number,
                    commit.Mutation.OpeningHistory.Kind,
                    commit.Mutation.OpeningHistory.Amount));
                _nextAccountNumber = commit.Mutation.NextCounterValue;
                _counterVersion = NewVersion();
                decision = new AccountOpeningStoredDecision(
                    commit.Operation.RequestHash,
                    AccountOpeningStoredDecisionKind.Succeeded,
                    opened,
                    null);
            }
            else if (commit.Mutation is null && commit.Rejection is not null)
            {
                decision = new AccountOpeningStoredDecision(
                    commit.Operation.RequestHash,
                    AccountOpeningStoredDecisionKind.Rejected,
                    null,
                    commit.Rejection);
            }
            else
            {
                return Task.FromResult(new AccountOpeningCommitResult(
                    AccountOpeningCommitStatus.OutcomeUnknown,
                    null));
            }

            _operations.Add(operationId, new StoredOperation(
                StoredOperationKind.AccountOpening,
                commit.Operation.RequestHash,
                decision,
                OperationMetadata(
                    commit.Operation.ActorId,
                    commit.Event.EventId,
                    commit.Operation.ActorId == "admin" ? OperationAccess.Admin : OperationAccess.Bank,
                    decision.Kind == AccountOpeningStoredDecisionKind.Succeeded,
                    decision.Kind == AccountOpeningStoredDecisionKind.Succeeded
                        ? 201
                        : RejectionStatus(decision.Error),
                    decision.Kind == AccountOpeningStoredDecisionKind.Succeeded
                        ? AccountJson(decision.Account!, commit.Event.EventId)
                        : ErrorJson(decision.Error!.Value.ToString()))));
            return Task.FromResult(new AccountOpeningCommitResult(
                AccountOpeningCommitStatus.Committed,
                decision));
        }
    }

    public Task<TransactionApplicationReadResult> ReadAsync(
        TransactionApplicationReadRequest request,
        CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            var numbers = request.AccountNumbers.ToHashSet(StringComparer.Ordinal);
            TransactionDocument? original = null;
            var originalExists = request.OriginalTransactionId is not null &&
                _transactions.TryGetValue(request.OriginalTransactionId, out original);
            if (original is not null)
            {
                if (original.Transaction.Payer is not null)
                {
                    numbers.Add(original.Transaction.Payer.Value.Number);
                }
                if (original.Transaction.Recipient is not null)
                {
                    numbers.Add(original.Transaction.Recipient.Value.Number);
                }
            }

            var accounts = numbers
                .Where(_accounts.ContainsKey)
                .Select(number =>
                {
                    var account = _accounts[number];
                    return new TransactionApplicationStoreAccount(account.State, account.Version);
                })
                .ToArray();
            _operations.TryGetValue((request.ActorId, request.OperationKey), out var operation);

            return Task.FromResult(new TransactionApplicationReadResult(
                TransactionApplicationReadStatus.Succeeded,
                new TransactionApplicationSnapshot(
                    TransactionActor(request.ActorId),
                    accounts,
                    original is null
                        ? null
                        : new TransactionApplicationStoreTransaction(original.Transaction, original.Version),
                    originalExists,
                    ToTransactionDecision(operation))));
        }
    }

    async Task<AccountDetails?> IAccountQueryStore.GetAsync(
        string number,
        CancellationToken cancellationToken)
    {
        await Task.Yield();
        lock (_sync)
        {
            return ToAccountDetails(number);
        }
    }

    public Task<string?> FindEventIdAsync(
        string normalizedCode,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            return Task.FromResult(_eventIdsByCode.GetValueOrDefault(normalizedCode));
        }
    }

    public Task<AccountDetails?> FindByNameAsync(
        string eventId,
        string normalizedName,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            return Task.FromResult(_names.TryGetValue((eventId, normalizedName), out var number)
                ? ToAccountDetails(number)
                : null);
        }
    }

    public Task<SettledOperation?> FindAsync(
        string actorId,
        Guid operationKey,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            return Task.FromResult(_operations.TryGetValue(
                    (actorId, operationKey.ToString("D")),
                    out var operation)
                ? operation.Operation
                : null);
        }
    }

    public Task<AccountQueryResult> SearchAsync(
        AccountSearch search,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            var offset = 0;
            if (search.Cursor is not null)
            {
                if (!_accountCursors.TryGetValue(search.Cursor, out var state) ||
                    state.ActorId != search.ActorId ||
                    state.EventId != search.EventId ||
                    state.Number != search.Number ||
                    state.NormalizedName != search.NormalizedName)
                {
                    return Task.FromResult(new AccountQueryResult(AccountQueryStatus.InvalidCursor));
                }
                offset = state.Offset;
            }

            if (!_events.ContainsKey(search.EventId))
            {
                return Task.FromResult(new AccountQueryResult(AccountQueryStatus.NotFound));
            }

            var entries = _accounts.Values
                .Where(account => account.State.EventId == search.EventId)
                .Where(account => search.Number is null || account.State.Number == search.Number)
                .Where(account => search.NormalizedName is null ||
                    _names.TryGetValue((search.EventId, search.NormalizedName), out var number) &&
                    account.State.Number == number)
                .OrderBy(account => int.Parse(account.State.Number))
                .Select(account => ToAccountDetails(account.State.Number)!)
                .ToArray();
            if (offset < 0 || offset > entries.Length)
            {
                return Task.FromResult(new AccountQueryResult(AccountQueryStatus.InvalidCursor));
            }

            var pageItems = entries.Skip(offset).Take(search.PageSize).ToArray();
            var nextOffset = offset + pageItems.Length;
            string? nextCursor = null;
            if (nextOffset < entries.Length)
            {
                nextCursor = $"account-{Guid.NewGuid():N}";
                _accountCursors.Add(nextCursor, new AccountCursorState(
                    search.ActorId,
                    search.EventId,
                    search.Number,
                    search.NormalizedName,
                    nextOffset));
            }

            return Task.FromResult(new AccountQueryResult(
                AccountQueryStatus.Success,
                Page: new AccountPage(pageItems, nextCursor)));
        }
    }

    public Task<HistoryQueryResult> QueryAsync(
        HistoryQuery query,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            var offset = 0;
            if (query.Cursor is not null)
            {
                if (!_historyCursors.TryGetValue(query.Cursor, out var state) ||
                    state.ActorId != query.ActorId ||
                    state.EventId != query.EventId ||
                    state.AccountNumber != query.AccountNumber)
                {
                    return Task.FromResult(new HistoryQueryResult(HistoryQueryStatus.InvalidCursor));
                }
                offset = state.Offset;
            }

            if (!_events.ContainsKey(query.EventId))
            {
                return Task.FromResult(new HistoryQueryResult(HistoryQueryStatus.NotFound));
            }

            var entries = BuildHistoryEntries(query.EventId, query.AccountNumber);
            if (offset < 0 || offset > entries.Count)
            {
                return Task.FromResult(new HistoryQueryResult(HistoryQueryStatus.InvalidCursor));
            }

            var page = entries.Skip(offset).Take(query.PageSize).ToArray();
            var nextOffset = offset + page.Length;
            string? nextCursor = null;
            if (nextOffset < entries.Count)
            {
                nextCursor = $"history-{Guid.NewGuid():N}";
                _historyCursors.Add(nextCursor, new HistoryCursorState(
                    query.ActorId,
                    query.EventId,
                    query.AccountNumber,
                    nextOffset));
            }

            return Task.FromResult(new HistoryQueryResult(
                HistoryQueryStatus.Success,
                new HistoryPage(page, nextCursor)));
        }
    }

    public Task<TransactionApplicationCommitResult> CommitAsync(
        TransactionApplicationCommit commit,
        CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (!TransactionActorMatches(commit.Actor) ||
                commit.Accounts.Any(expected => !TransactionAccountMatches(expected)) ||
                commit.OriginalTransaction is not null &&
                    !TransactionMatches(commit.OriginalTransaction))
            {
                return Task.FromResult(new TransactionApplicationCommitResult(
                    TransactionApplicationCommitStatus.ConditionFailed,
                    null));
            }

            var operationId = (commit.Operation.ActorId, commit.Operation.OperationKey);
            if (_operations.TryGetValue(operationId, out var existing))
            {
                return Task.FromResult(existing.Kind == StoredOperationKind.TransactionApplication &&
                    existing.RequestHash.Equals(commit.Operation.RequestHash, StringComparison.Ordinal)
                        ? new TransactionApplicationCommitResult(
                            TransactionApplicationCommitStatus.Committed,
                            (TransactionApplicationStoredDecision)existing.Decision)
                        : new TransactionApplicationCommitResult(
                            TransactionApplicationCommitStatus.ConditionFailed,
                            null));
            }

            TransactionApplicationStoredDecision decision;
            if (commit.Mutation is not null && commit.Rejection is null)
            {
                if (!ValidateMutation(commit.Mutation))
                {
                    return Task.FromResult(new TransactionApplicationCommitResult(
                        TransactionApplicationCommitStatus.OutcomeUnknown,
                        null));
                }

                foreach (var replacement in commit.Mutation.ReplacementAccounts)
                {
                    var current = _accounts[replacement.Number];
                    _accounts[replacement.Number] = current with
                    {
                        State = replacement,
                        Version = NewVersion()
                    };
                }

                if (commit.Mutation.ReversedOriginal is not null)
                {
                    var id = commit.Mutation.ReversedOriginal.Id;
                    var current = _transactions[id];
                    if (commit.Mutation.ReversedOriginalVersion != current.Version)
                    {
                        throw new InvalidOperationException("Reversal version changed during atomic mutation.");
                    }
                    _transactions[id] = new TransactionDocument(
                        commit.Mutation.ReversedOriginal,
                        NewVersion());
                }

                var history = commit.Mutation.History;
                _transactionHistory.Add(history);
                var original = new OriginalTransaction(
                    history.Id,
                    history.Kind,
                    history.EventId,
                    history.Payer,
                    history.Recipient,
                    history.Amount,
                    false);
                _transactions.Add(history.Id, new TransactionDocument(original, NewVersion()));
                decision = new TransactionApplicationStoredDecision(
                    commit.Operation.RequestHash,
                    TransactionApplicationStoredDecisionKind.Succeeded,
                    history.Id,
                    null);
            }
            else if (commit.Mutation is null && commit.Rejection is not null)
            {
                decision = new TransactionApplicationStoredDecision(
                    commit.Operation.RequestHash,
                    TransactionApplicationStoredDecisionKind.Rejected,
                    null,
                    commit.Rejection);
            }
            else
            {
                return Task.FromResult(new TransactionApplicationCommitResult(
                    TransactionApplicationCommitStatus.OutcomeUnknown,
                    null));
            }

            var transactionAccess = commit.Operation.ActorId == "admin"
                ? OperationAccess.Admin
                : _accounts.TryGetValue(ActorNumber(commit.Operation.ActorId), out var transactionActor) &&
                    transactionActor.State.Kind == AccountKind.Business
                    ? OperationAccess.Store
                    : OperationAccess.Bank;
            var transactionEventId = commit.Accounts.FirstOrDefault()?.EventId;
            if (transactionEventId is null && commit.OriginalTransaction is not null &&
                _transactions.TryGetValue(
                    commit.OriginalTransaction.TransactionId,
                    out var originalDocument))
            {
                transactionEventId = originalDocument.Transaction.EventId;
            }
            _operations.Add(operationId, new StoredOperation(
                StoredOperationKind.TransactionApplication,
                commit.Operation.RequestHash,
                decision,
                OperationMetadata(
                    commit.Operation.ActorId,
                    transactionEventId,
                    transactionAccess,
                    decision.Kind == TransactionApplicationStoredDecisionKind.Succeeded,
                    decision.Kind == TransactionApplicationStoredDecisionKind.Succeeded
                        ? 201
                        : RejectionStatus(decision.Error),
                    decision.Kind == TransactionApplicationStoredDecisionKind.Succeeded
                        ? TransactionJson(commit.Mutation!)
                        : ErrorJson(decision.Error!.Value.ToString()))));
            return Task.FromResult(new TransactionApplicationCommitResult(
                TransactionApplicationCommitStatus.Committed,
                decision));
        }
    }

    private bool AccountOpeningActorMatches(AccountOpeningExpectedActor? expected)
    {
        if (expected is null)
        {
            return true;
        }

        var actor = FindAccountActor(expected.ActorId);
        return expected.Exists == actor.Exists &&
            expected.EventId == actor.EventId &&
            expected.AccountNumber == actor.Number &&
            expected.IsAuthorizedBankEmployee == actor.BankRole &&
            expected.Version == actor.Version;
    }

    private bool TransactionActorMatches(TransactionApplicationExpectedActor? expected)
    {
        if (expected is null)
        {
            return true;
        }

        var actual = TransactionActor(expected.ActorId);
        return expected.MustExist == actual.Exists &&
            expected.EventId == actual.EventId &&
            expected.AccountNumber == actual.AccountNumber &&
            expected.Permission == actual.Permission &&
            expected.Version == actual.Version;
    }

    private bool TransactionAccountMatches(TransactionApplicationExpectedAccount expected)
    {
        if (!_accounts.TryGetValue(expected.AccountNumber, out var actual))
        {
            return !expected.MustExist && expected.Version is null;
        }

        return expected.MustExist &&
            expected.EventId == actual.State.EventId &&
            expected.Version == actual.Version;
    }

    private bool TransactionMatches(TransactionApplicationExpectedTransaction expected)
    {
        if (!_transactions.TryGetValue(expected.TransactionId, out var actual))
        {
            return !expected.MustExist && expected.Version is null;
        }

        return expected.MustExist && expected.Version == actual.Version;
    }

    private bool ValidateMutation(TransactionApplicationMutation mutation)
    {
        var replacements = mutation.ReplacementAccounts.ToArray();
        if (replacements.Select(item => item.Number).Distinct(StringComparer.Ordinal).Count() != replacements.Length ||
            _transactions.ContainsKey(mutation.History.Id) ||
            _transactionHistory.Any(item => item.Id == mutation.History.Id))
        {
            return false;
        }

        foreach (var replacement in replacements)
        {
            if (!_accounts.TryGetValue(replacement.Number, out var current) ||
                current.State.EventId != replacement.EventId ||
                current.State.Kind != replacement.Kind)
            {
                return false;
            }
        }

        if (mutation.ReversedOriginal is not null &&
            (!_transactions.TryGetValue(mutation.ReversedOriginal.Id, out var original) ||
             mutation.ReversedOriginalVersion is null ||
             original.Version != mutation.ReversedOriginalVersion))
        {
            return false;
        }

        return true;
    }

    private IntegrationActor FindAccountActor(string actorId)
    {
        if (_accounts.TryGetValue(ActorNumber(actorId), out var account) &&
            ActorId(account.State.EventId, account.State.Number).Equals(actorId, StringComparison.Ordinal))
        {
            return new IntegrationActor(
                true,
                account.State.EventId,
                account.State.Number,
                account.BankRole,
                account.Version);
        }

        return new IntegrationActor(false, null, null, false, null);
    }

    private TransactionApplicationStoreActor TransactionActor(string actorId)
    {
        var actor = FindAccountActor(actorId);
        if (!actor.Exists || !_accounts.TryGetValue(actor.Number!, out var account))
        {
            return new TransactionApplicationStoreActor(
                false,
                null,
                null,
                TransactionApplicationActorPermission.Other,
                null);
        }

        var permission = account.BankRole
            ? TransactionApplicationActorPermission.AuthorizedBankEmployee
            : account.State.Kind == AccountKind.Business
                ? TransactionApplicationActorPermission.Store
                : TransactionApplicationActorPermission.Other;
        return new TransactionApplicationStoreActor(
            true,
            actor.EventId,
            actor.Number,
            permission,
            actor.Version);
    }

    private IReadOnlyList<HistoryItem> BuildHistoryEntries(
        string eventId,
        string? accountNumber)
    {
        var opening = _openingHistory
            .Where(item => item.EventId == eventId &&
                (accountNumber is null || item.AccountNumber == accountNumber))
            .Select(item => new HistoryItem(
                $"opening:{item.AccountNumber}",
                item.Kind,
                DateTimeOffset.UnixEpoch,
                item.Amount,
                null,
                HistoryParty(item.AccountNumber),
                false,
                null));
        var transactions = _transactionHistory
            .Where(item => item.EventId == eventId &&
                (accountNumber is null ||
                 item.Payer?.Number == accountNumber ||
                 item.Recipient?.Number == accountNumber))
            .Select(item => new HistoryItem(
                item.Id,
                item.Kind,
                item.OccurredAt,
                item.Amount.Value,
                item.Payer is null ? null : HistoryParty(item.Payer.Value.Number),
                item.Recipient is null ? null : HistoryParty(item.Recipient.Value.Number),
                item.Kind is TransactionKind.Payment or TransactionKind.Salary &&
                    _transactions.TryGetValue(item.Id, out var transaction) &&
                    transaction.Transaction.IsReversed,
                item.OriginalTransactionId));
        return opening.Concat(transactions)
            .OrderByDescending(item => item.OccurredAt)
            .ThenByDescending(item => item.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private AccountDetails? ToAccountDetails(string number)
    {
        if (!_accounts.TryGetValue(number, out var account) ||
            !_names.TryGetValue((account.State.EventId, GetName(number)), out _))
        {
            return null;
        }
        var name = GetName(number);
        return new AccountDetails(
            account.State.EventId,
            account.State.Number,
            account.State.Kind,
            name,
            account.State.Balance,
            account.BankRole);
    }

    private string GetName(string number) =>
        _names.First(item => item.Value == number).Key.Name;

    private HistoryParty HistoryParty(string number)
    {
        var name = GetName(number);
        return new HistoryParty(number, name);
    }

    private BankRoleAccount? BankRoleAccount(string number)
    {
        if (!_accounts.TryGetValue(number, out var account))
        {
            return null;
        }

        return new BankRoleAccount(
            account.State.EventId,
            account.State.Number,
            account.State.Kind,
            account.BankRole,
            account.Version);
    }

    private static object AccountJson(OpenedAccount account, string eventId) => new
    {
        number = account.Number,
        eventId,
        kind = account.Kind == AccountKind.Person ? "person" : "business",
        name = account.Name,
        balance = account.Balance.ToString(),
        bankRole = account.BankRole
    };

    private object TransactionJson(TransactionApplicationMutation mutation)
    {
        var history = mutation.History;
        var amount = history.Amount.Value.ToString();
        return history.Kind switch
        {
            TransactionKind.Payment or TransactionKind.Salary => new
            {
                transactionId = history.Id,
                amount,
                source = new { number = history.Payer!.Value.Number, name = GetName(history.Payer.Value.Number) },
                destination = new { number = history.Recipient!.Value.Number, name = GetName(history.Recipient.Value.Number) }
            },
            TransactionKind.Deposit or TransactionKind.Withdrawal => new
            {
                transactionId = history.Id,
                number = mutation.ReplacementAccounts.Single().Number,
                kind = history.Kind == TransactionKind.Deposit ? "deposit" : "withdrawal",
                amount,
                balance = mutation.ReplacementAccounts.Single().Balance.ToString()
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

    private static object ErrorJson(string code) => new
    {
        error = new
        {
            code = ToApiCode(code),
            message = "操作が拒否されました。",
            field = (string?)null,
            requestId = (string?)null
        }
    };

    private static string ToApiCode(string code) => string.Concat(code.Select((character, index) =>
        char.IsUpper(character) && index > 0 ? "_" + character : character.ToString())).ToUpperInvariant();

    private static int RejectionStatus(AccountOpeningErrorCode? error) => error switch
    {
        AccountOpeningErrorCode.DuplicateName or AccountOpeningErrorCode.AccountNumbersExhausted or
        AccountOpeningErrorCode.IdempotencyConflict => 409,
        AccountOpeningErrorCode.Forbidden => 403,
        AccountOpeningErrorCode.EventNotFound => 404,
        _ => 400
    };

    private static int RejectionStatus(TransactionApplicationErrorCode? error) => error switch
    {
        TransactionApplicationErrorCode.Forbidden => 403,
        TransactionApplicationErrorCode.AccountNotFound or TransactionApplicationErrorCode.OriginalTransactionNotFound => 404,
        TransactionApplicationErrorCode.EventMismatch or TransactionApplicationErrorCode.InsufficientFunds or
        TransactionApplicationErrorCode.ReversalNotAllowed or TransactionApplicationErrorCode.AlreadyReversed or
        TransactionApplicationErrorCode.IdempotencyConflict => 409,
        _ => 400
    };

    private static int RejectionStatus(BankRoleError error) => error switch
    {
        BankRoleError.Forbidden => 403,
        BankRoleError.AccountNotFound => 404,
        BankRoleError.IdempotencyConflict => 409,
        _ => 400
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static SettledOperation OperationMetadata(
        string actorId,
        string? eventId,
        OperationAccess access,
        bool succeeded,
        int httpStatus,
        object result) => new(
            actorId,
            eventId,
            access,
            succeeded ? OperationState.Succeeded : OperationState.Rejected,
            httpStatus,
            JsonSerializer.SerializeToElement(result, JsonOptions));

    private static BankRoleDecision? ToBankRoleDecision(StoredOperation? operation)
    {
        if (operation is null)
        {
            return null;
        }

        return operation.Kind == StoredOperationKind.BankRole
            ? (BankRoleDecision)operation.Decision
            : new BankRoleDecision(
                operation.RequestHash,
                null,
                BankRoleError.IdempotencyConflict);
    }

    private static AccountOpeningStoredDecision? ToOpeningDecision(StoredOperation? operation)
    {
        if (operation is null)
        {
            return null;
        }

        return operation.Kind == StoredOperationKind.AccountOpening
            ? (AccountOpeningStoredDecision)operation.Decision
            : new AccountOpeningStoredDecision(
                operation.RequestHash,
                AccountOpeningStoredDecisionKind.Rejected,
                null,
                AccountOpeningErrorCode.IdempotencyConflict);
    }

    private static TransactionApplicationStoredDecision? ToTransactionDecision(StoredOperation? operation)
    {
        if (operation is null)
        {
            return null;
        }

        return operation.Kind == StoredOperationKind.TransactionApplication
            ? (TransactionApplicationStoredDecision)operation.Decision
            : new TransactionApplicationStoredDecision(
                operation.RequestHash,
                TransactionApplicationStoredDecisionKind.Rejected,
                null,
                TransactionApplicationErrorCode.IdempotencyConflict);
    }

    private static string ActorNumber(string actorId)
    {
        var separator = actorId.IndexOf(':');
        return separator >= 0 ? actorId[(separator + 1)..] : string.Empty;
    }

    private static string ActorId(string eventId, string number) => $"{eventId}:{number}";
    private static string NewVersion() => Guid.NewGuid().ToString("N");

    private sealed record EventDocument(string Code);
    private sealed record AccountDocument(AccountState State, bool BankRole, string Version);
    private sealed record TransactionDocument(OriginalTransaction Transaction, string Version);
    private sealed record OpeningRecord(
        string EventId,
        string AccountNumber,
        TransactionKind Kind,
        BigInteger Amount);
    private sealed record HistoryCursorState(
        string ActorId,
        string EventId,
        string? AccountNumber,
        int Offset);
    private sealed record AccountCursorState(
        string ActorId,
        string EventId,
        string? Number,
        string? NormalizedName,
        int Offset);
    private sealed record StoredOperation(
        StoredOperationKind Kind,
        string RequestHash,
        object Decision,
        SettledOperation Operation);
    private sealed record IntegrationActor(
        bool Exists,
        string? EventId,
        string? Number,
        bool BankRole,
        string? Version);

    private enum StoredOperationKind
    {
        EventCreation,
        AccountOpening,
        TransactionApplication,
        BankRole
    }
}

internal sealed record IntegrationHistoryEntry(
    TransactionKind Kind,
    BigInteger Amount,
    string? PayerAccountNumber,
    string? RecipientAccountNumber,
    string? OriginalTransactionId);
