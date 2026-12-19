using System.Numerics;
using ChanPay.Domain;

namespace ChanPay.Application.Tests;

/// <summary>
/// Test-only, in-memory atomic fake. It deliberately serializes commits and simulates optimistic
/// conditions; it is not a production store and does not prove Cosmos DB transaction or ETag behavior.
/// </summary>
internal sealed class TransactionApplicationFakeStore : ITransactionApplicationStore
{
    private readonly object _sync = new();
    private readonly object _gateSync = new();
    private readonly Dictionary<string, AccountDocument> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActorDocument> _actors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TransactionDocument> _transactions = new(StringComparer.Ordinal);
    private readonly Dictionary<(string ActorId, string OperationKey), TransactionApplicationStoredDecision> _operations = [];
    private readonly List<TransactionApplicationHistoryEntry> _history = [];
    private readonly HashSet<string> _unknownAfterCommit = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unknownWithReadFailure = new(StringComparer.Ordinal);
    private TaskCompletionSource? _commitGate;
    private TaskCompletionSource? _commitsArrived;
    private int _commitsToWaitFor;
    private int _readFailures;
    private bool _alwaysConditionFailure;

    public TaskCompletionSource? CommitsArrived => _commitsArrived;
    public IReadOnlyList<TransactionApplicationHistoryEntry> History
    {
        get
        {
            lock (_sync)
            {
                return _history.ToArray();
            }
        }
    }

    public void AddAccount(
        string eventId,
        string number,
        AccountKind kind,
        BigInteger balance,
        string? actorId = null,
        bool bankRole = false,
        string? actorEventId = null)
    {
        lock (_sync)
        {
            var accountVersion = NewVersion();
            _accounts.Add(number, new AccountDocument(new AccountState(eventId, number, kind, balance), accountVersion));
            if (actorId is not null)
            {
                var permission = bankRole
                    ? TransactionApplicationActorPermission.AuthorizedBankEmployee
                    : kind == AccountKind.Business
                        ? TransactionApplicationActorPermission.Store
                        : TransactionApplicationActorPermission.Other;
                _actors.Add(actorId, new ActorDocument(actorEventId ?? eventId, number, permission, accountVersion));
            }
        }
    }

    public void SetBankRole(string actorId, bool authorized)
    {
        lock (_sync)
        {
            var actor = _actors[actorId];
            _actors[actorId] = actor with
            {
                Permission = authorized
                    ? TransactionApplicationActorPermission.AuthorizedBankEmployee
                    : TransactionApplicationActorPermission.Other,
                Version = NewVersion()
            };
        }
    }

    public AccountState Account(string number)
    {
        lock (_sync)
        {
            return _accounts[number].State;
        }
    }

    public OriginalTransaction Transaction(string id)
    {
        lock (_sync)
        {
            return _transactions[id].Transaction;
        }
    }

    public TransactionApplicationStoredDecision? Operation(string actorId, Guid key)
    {
        lock (_sync)
        {
            return _operations.GetValueOrDefault((actorId, key.ToString("D")));
        }
    }

    public void PauseCommits(int count)
    {
        lock (_gateSync)
        {
            _commitGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _commitsArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _commitsToWaitFor = count;
        }
    }

    public void ReleaseCommits() => _commitGate?.TrySetResult();
    public void AlwaysFailConditions() => _alwaysConditionFailure = true;
    public void FailNextRead() => Interlocked.Increment(ref _readFailures);

    public void ReturnOutcomeUnknownAfterCommit(Guid key, bool failResolutionRead = false)
    {
        lock (_sync)
        {
            var value = key.ToString("D");
            _unknownAfterCommit.Add(value);
            if (failResolutionRead)
            {
                _unknownWithReadFailure.Add(value);
            }
        }
    }

    public Task<TransactionApplicationReadResult> ReadAsync(
        TransactionApplicationReadRequest request,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _readFailures, 0) != 0)
        {
            return Task.FromResult(new TransactionApplicationReadResult(
                TransactionApplicationReadStatus.TemporaryFailure,
                null));
        }

        lock (_sync)
        {
            var actor = _actors.TryGetValue(request.ActorId, out var actorDocument)
                ? new TransactionApplicationStoreActor(
                    true,
                    actorDocument.EventId,
                    actorDocument.AccountNumber,
                    actorDocument.Permission,
                    actorDocument.Version)
                : new TransactionApplicationStoreActor(
                    false,
                    null,
                    null,
                    TransactionApplicationActorPermission.Other,
                    null);

            var numbers = request.AccountNumbers.ToHashSet(StringComparer.Ordinal);
            TransactionDocument? originalDocument = null;
            var originalExists = request.OriginalTransactionId is not null &&
                _transactions.TryGetValue(request.OriginalTransactionId, out originalDocument);
            if (originalExists && originalDocument is not null)
            {
                if (originalDocument.Transaction.Payer is not null)
                {
                    numbers.Add(originalDocument.Transaction.Payer.Value.Number);
                }
                if (originalDocument.Transaction.Recipient is not null)
                {
                    numbers.Add(originalDocument.Transaction.Recipient.Value.Number);
                }
            }

            var accounts = numbers
                .Where(_accounts.ContainsKey)
                .Select(number =>
                {
                    var document = _accounts[number];
                    return new TransactionApplicationStoreAccount(document.State, document.Version);
                })
                .ToArray();
            var original = originalDocument is not null
                ? new TransactionApplicationStoreTransaction(
                    originalDocument.Transaction,
                    originalDocument.Version)
                : null;
            _operations.TryGetValue((request.ActorId, request.OperationKey), out var operation);

            return Task.FromResult(new TransactionApplicationReadResult(
                TransactionApplicationReadStatus.Succeeded,
                new TransactionApplicationSnapshot(actor, accounts, original, originalExists, operation)));
        }
    }

    public async Task<TransactionApplicationCommitResult> CommitAsync(
        TransactionApplicationCommit commit,
        CancellationToken cancellationToken = default)
    {
        await WaitAtCommitGateAsync(cancellationToken).ConfigureAwait(false);

        lock (_sync)
        {
            if (_alwaysConditionFailure || !ActorMatches(commit.Actor) ||
                commit.Accounts.Any(expected => !AccountMatches(expected)) ||
                commit.OriginalTransaction is not null && !TransactionMatches(commit.OriginalTransaction))
            {
                return new TransactionApplicationCommitResult(
                    TransactionApplicationCommitStatus.ConditionFailed,
                    null);
            }

            var operationId = (commit.Operation.ActorId, commit.Operation.OperationKey);
            if (_operations.TryGetValue(operationId, out var existing))
            {
                return string.Equals(existing.RequestHash, commit.Operation.RequestHash, StringComparison.Ordinal)
                    ? new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.Committed, existing)
                    : new TransactionApplicationCommitResult(TransactionApplicationCommitStatus.ConditionFailed, null);
            }

            TransactionApplicationStoredDecision decision;
            if (commit.Mutation is not null && commit.Rejection is null)
            {
                ApplyMutation(commit.Mutation);
                decision = new TransactionApplicationStoredDecision(
                    commit.Operation.RequestHash,
                    TransactionApplicationStoredDecisionKind.Succeeded,
                    commit.Mutation.History.Id,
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
                return new TransactionApplicationCommitResult(
                    TransactionApplicationCommitStatus.OutcomeUnknown,
                    null);
            }

            _operations.Add(operationId, decision);
            if (_unknownWithReadFailure.Remove(commit.Operation.OperationKey))
            {
                Interlocked.Increment(ref _readFailures);
            }
            var status = _unknownAfterCommit.Remove(commit.Operation.OperationKey)
                ? TransactionApplicationCommitStatus.OutcomeUnknown
                : TransactionApplicationCommitStatus.Committed;
            return new TransactionApplicationCommitResult(
                status,
                status == TransactionApplicationCommitStatus.Committed ? decision : null);
        }
    }

    private void ApplyMutation(TransactionApplicationMutation mutation)
    {
        var replacements = mutation.ReplacementAccounts.ToArray();
        if (replacements.Select(item => item.Number).Distinct(StringComparer.Ordinal).Count() != replacements.Length)
        {
            throw new InvalidOperationException("The fake store received duplicate account replacements.");
        }
        if (_transactions.ContainsKey(mutation.History.Id) ||
            _history.Any(item => item.Id.Equals(mutation.History.Id, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("The fake store received a duplicate history ID.");
        }
        foreach (var replacement in replacements)
        {
            if (!_accounts.TryGetValue(replacement.Number, out var current) ||
                current.State.EventId != replacement.EventId || current.State.Kind != replacement.Kind)
            {
                throw new InvalidOperationException("The fake store received an invalid account replacement.");
            }
        }
        if (mutation.ReversedOriginal is not null &&
            (!_transactions.TryGetValue(mutation.ReversedOriginal.Id, out var original) ||
             mutation.ReversedOriginalVersion is null ||
             original.Version != mutation.ReversedOriginalVersion))
        {
            throw new InvalidOperationException("The fake store received an invalid reversed original.");
        }

        foreach (var replacement in replacements)
        {
            var version = NewVersion();
            _accounts[replacement.Number] = new AccountDocument(replacement, version);
            foreach (var actor in _actors.Where(item =>
                         item.Value.AccountNumber == replacement.Number &&
                         item.Value.EventId == replacement.EventId).Select(item => item.Key).ToArray())
            {
                _actors[actor] = _actors[actor] with { Version = version };
            }
        }

        if (mutation.ReversedOriginal is not null)
        {
            var id = mutation.ReversedOriginal.Id;
            _transactions[id] = new TransactionDocument(mutation.ReversedOriginal, NewVersion());
        }

        var history = mutation.History;
        _history.Add(history);
        var transaction = new OriginalTransaction(
            history.Id,
            history.Kind,
            history.EventId,
            history.Payer,
            history.Recipient,
            history.Amount,
            IsReversed: false);
        _transactions.Add(history.Id, new TransactionDocument(transaction, NewVersion()));
    }

    private bool ActorMatches(TransactionApplicationExpectedActor? expected)
    {
        if (expected is null)
        {
            return true;
        }
        if (!_actors.TryGetValue(expected.ActorId, out var actual))
        {
            return !expected.MustExist && expected.EventId is null && expected.AccountNumber is null &&
                expected.Permission == TransactionApplicationActorPermission.Other && expected.Version is null;
        }
        return expected.MustExist && expected.EventId == actual.EventId &&
            expected.AccountNumber == actual.AccountNumber && expected.Permission == actual.Permission &&
            expected.Version == actual.Version;
    }

    private bool AccountMatches(TransactionApplicationExpectedAccount expected)
    {
        if (!_accounts.TryGetValue(expected.AccountNumber, out var actual))
        {
            return !expected.MustExist && expected.Version is null;
        }
        return expected.MustExist && expected.EventId == actual.State.EventId &&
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

    private async Task WaitAtCommitGateAsync(CancellationToken cancellationToken)
    {
        Task? gate = null;
        TaskCompletionSource? arrived = null;
        lock (_gateSync)
        {
            if (_commitsToWaitFor > 0)
            {
                gate = _commitGate?.Task;
                arrived = _commitsArrived;
                _commitsToWaitFor--;
                if (_commitsToWaitFor == 0)
                {
                    arrived?.TrySetResult();
                }
            }
        }
        if (gate is not null)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static string NewVersion() => Guid.NewGuid().ToString("N");
    private sealed record AccountDocument(AccountState State, string Version);
    private sealed record ActorDocument(
        string EventId,
        string AccountNumber,
        TransactionApplicationActorPermission Permission,
        string Version);
    private sealed record TransactionDocument(OriginalTransaction Transaction, string Version);
}
