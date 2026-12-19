using System.Collections.Concurrent;
using ChanPay.Domain;

namespace ChanPay.Application.Tests;

internal sealed class LockingAtomicAccountOpeningStore : IAccountOpeningStore
{
    private readonly object _sync = new();
    private readonly Dictionary<string, string> _events = new(StringComparer.Ordinal)
    {
        ["event-1"] = "alpha",
        ["event-2"] = "beta"
    };
    private readonly Dictionary<string, ActorState> _actors = new(StringComparer.Ordinal)
    {
        ["bank-1"] = new("event-1", "101", true, "actor-1"),
        ["bank-2"] = new("event-2", "202", true, "actor-2")
    };
    private readonly HashSet<(string EventId, string Name)> _nameClaims = [];
    private readonly Dictionary<(string ActorId, string OperationKey), AccountOpeningStoredDecision> _operations = [];
    private readonly List<AccountOpeningMutation> _mutations = [];
    private readonly object _gateSync = new();
    private readonly HashSet<string> _unknownAfterCommit = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unknownWithReadFailure = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _revokeAfterUnknownCommit = new(StringComparer.Ordinal);
    private TaskCompletionSource? _readGate;
    private TaskCompletionSource? _readArrived;
    private bool _failReadAfterGate;
    private int _readFailures;
    private int _readCollisions;
    private int _commitFailures;
    private bool _alwaysConditionFailure;
    private int _counter = 101;
    private int _counterVersion = 1;
    private TaskCompletionSource? _commitGate;
    private int _commitsToWaitFor;
    private TaskCompletionSource? _commitsArrived;

    public IReadOnlyList<AccountOpeningMutation> Mutations
    {
        get
        {
            lock (_sync)
            {
                return _mutations.ToArray();
            }
        }
    }

    public TaskCompletionSource? CommitGate => _commitGate;
    public TaskCompletionSource? CommitsArrived => _commitsArrived;
    public TaskCompletionSource? ReadArrived => _readArrived;

    public IReadOnlyList<AccountOpeningStoredDecision> Decisions
    {
        get
        {
            lock (_sync)
            {
                return _operations.Values.ToArray();
            }
        }
    }

    public void SetCounter(int value)
    {
        lock (_sync)
        {
            _counter = value;
            _counterVersion++;
        }
    }

    public void RevokeBankRole(string actorId)
    {
        lock (_sync)
        {
            _actors[actorId] = _actors[actorId] with
            {
                IsAuthorized = false,
                Version = Guid.NewGuid().ToString("N")
            };
        }
    }

    public void ReturnOutcomeUnknownAfterCommit(
        Guid operationKey,
        bool failResolutionRead = false,
        string? revokeActorAfterCommit = null)
    {
        lock (_sync)
        {
            var key = operationKey.ToString("D");
            _unknownAfterCommit.Add(key);
            if (failResolutionRead)
            {
                _unknownWithReadFailure.Add(key);
            }

            if (revokeActorAfterCommit is not null)
            {
                _revokeAfterUnknownCommit.Add(key, revokeActorAfterCommit);
            }
        }
    }

    public void FailNextRead() => Interlocked.Increment(ref _readFailures);
    public void CollideNextRead() => Interlocked.Increment(ref _readCollisions);
    public void AlwaysFailConditions() => _alwaysConditionFailure = true;

    public void PauseNextReadAndThenFail()
    {
        lock (_sync)
        {
            _readGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _readArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _failReadAfterGate = true;
        }
    }

    public void ReleaseRead() => _readGate?.SetResult();

    public void FailNextCommit() => Interlocked.Increment(ref _commitFailures);

    public void PauseCommits(int count)
    {
        lock (_gateSync)
        {
            _commitGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _commitsArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _commitsToWaitFor = count;
        }
    }

    public void ReleaseCommits() => _commitGate?.SetResult();

    public async Task<AccountOpeningReadResult> ReadAsync(
        AccountOpeningReadRequest request,
        CancellationToken cancellationToken = default)
    {
        Task? readGate = null;
        lock (_sync)
        {
            if (_failReadAfterGate)
            {
                _failReadAfterGate = false;
                readGate = _readGate?.Task;
                _readArrived?.SetResult();
            }
        }

        if (readGate is not null)
        {
            await readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new AccountOpeningReadResult(AccountOpeningReadStatus.TemporaryFailure, null);
        }

        if (Interlocked.Exchange(ref _readFailures, 0) != 0)
        {
            return new AccountOpeningReadResult(AccountOpeningReadStatus.TemporaryFailure, null);
        }
        if (Interlocked.Exchange(ref _readCollisions, 0) != 0)
        {
            return new AccountOpeningReadResult(AccountOpeningReadStatus.NameClaimHashCollision, null);
        }

        lock (_sync)
        {
            var hasEvent = _events.TryGetValue(request.EventId, out var code);
            var actor = _actors.TryGetValue(request.ActorId, out var actorState)
                ? new AccountOpeningStoreActor(true, actorState.EventId, actorState.AccountNumber, actorState.IsAuthorized, actorState.Version)
                : new AccountOpeningStoreActor(false, null, null, false, null);
            _operations.TryGetValue((request.ActorId, request.OperationKey), out var operation);

            return new AccountOpeningReadResult(
                AccountOpeningReadStatus.Succeeded,
                new AccountOpeningSnapshot(
                    new AccountOpeningStoreEvent(hasEvent, code),
                    actor,
                    new AccountOpeningCounter(_counter, _counterVersion.ToString()),
                    _nameClaims.Contains((request.EventId, request.NormalizedName)),
                    operation));
        }
    }

    public async Task<AccountOpeningCommitResult> CommitAsync(
        AccountOpeningCommit commit,
        CancellationToken cancellationToken = default)
    {
        await WaitAtCommitGateAsync(cancellationToken).ConfigureAwait(false);

        lock (_sync)
        {
            if (Interlocked.Exchange(ref _commitFailures, 0) != 0)
            {
                return new AccountOpeningCommitResult(AccountOpeningCommitStatus.FailedBeforeCommit, null);
            }

            var operationId = (commit.Operation.ActorId, commit.Operation.OperationKey);
            if (_alwaysConditionFailure)
            {
                return new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null);
            }

            if (_events.TryGetValue(commit.Event.EventId, out _) != commit.Event.Exists)
            {
                return new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null);
            }

            if (!ActorMatches(commit.Actor))
            {
                return new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null);
            }

            if (_operations.TryGetValue(operationId, out var existing))
            {
                return !existing.RequestHash.Equals(commit.Operation.RequestHash, StringComparison.Ordinal)
                    ? new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null)
                    : new AccountOpeningCommitResult(AccountOpeningCommitStatus.Committed, existing);
            }

            if (commit.Mutation is not null)
            {
                if (commit.Rejection is not null || commit.OpeningConditions is null ||
                    commit.OpeningConditions.CounterVersion != _counterVersion.ToString() ||
                    commit.OpeningConditions.ExpectedNextAccountNumber != _counter ||
                    !commit.OpeningConditions.NameClaimMustBeAbsent ||
                    _nameClaims.Contains((commit.Event.EventId, commit.Mutation.NameClaimValue)))
                {
                    return new AccountOpeningCommitResult(AccountOpeningCommitStatus.ConditionFailed, null);
                }
            }
            else if (commit.Rejection is null || commit.OpeningConditions is not null)
            {
                return new AccountOpeningCommitResult(AccountOpeningCommitStatus.OutcomeUnknown, null);
            }

            AccountOpeningStoredDecision decision;
            if (commit.Mutation is not null)
            {
                if (commit.Mutation.NextCounterValue != _counter + 1 ||
                    commit.Mutation.Account.Number != _counter.ToString())
                {
                    return new AccountOpeningCommitResult(AccountOpeningCommitStatus.OutcomeUnknown, null);
                }

                _counter = commit.Mutation.NextCounterValue;
                _counterVersion++;
                _nameClaims.Add((commit.Event.EventId, commit.Mutation.NameClaimValue));
                _mutations.Add(commit.Mutation);
                decision = new AccountOpeningStoredDecision(
                    commit.Operation.RequestHash,
                    AccountOpeningStoredDecisionKind.Succeeded,
                    commit.Mutation.Account,
                    null);
            }
            else
            {
                decision = new AccountOpeningStoredDecision(
                    commit.Operation.RequestHash,
                    AccountOpeningStoredDecisionKind.Rejected,
                    null,
                    commit.Rejection);
            }

            _operations.Add(operationId, decision);
            if (_unknownWithReadFailure.Remove(commit.Operation.OperationKey))
            {
                Interlocked.Increment(ref _readFailures);
            }

            if (_revokeAfterUnknownCommit.Remove(commit.Operation.OperationKey, out var actorToRevoke))
            {
                var actor = _actors[actorToRevoke];
                _actors[actorToRevoke] = actor with
                {
                    IsAuthorized = false,
                    Version = Guid.NewGuid().ToString("N")
                };
            }

            var status = _unknownAfterCommit.Remove(commit.Operation.OperationKey)
                ? AccountOpeningCommitStatus.OutcomeUnknown
                : AccountOpeningCommitStatus.Committed;
            return new AccountOpeningCommitResult(status, status == AccountOpeningCommitStatus.Committed ? decision : null);
        }
    }

    private bool ActorMatches(AccountOpeningExpectedActor? expected)
    {
        if (expected is null)
        {
            return true;
        }

        if (!_actors.TryGetValue(expected.ActorId, out var actual))
        {
            return !expected.Exists && expected.EventId is null && expected.AccountNumber is null &&
                !expected.IsAuthorizedBankEmployee && expected.Version is null;
        }

        return expected.Exists &&
            expected.EventId == actual.EventId &&
            expected.AccountNumber == actual.AccountNumber &&
            expected.IsAuthorizedBankEmployee == actual.IsAuthorized &&
            expected.Version == actual.Version;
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
                    arrived?.SetResult();
                }
            }
        }

        if (gate is not null)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record ActorState(string EventId, string AccountNumber, bool IsAuthorized, string Version);
}
