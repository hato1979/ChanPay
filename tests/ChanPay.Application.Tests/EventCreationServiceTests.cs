namespace ChanPay.Application.Tests;

[TestClass]
public sealed class EventCreationServiceTests
{
    private static readonly SessionPrincipal Admin = new(SessionPrincipalKind.Admin, "admin", null, null, false);
    private static readonly SessionPrincipal Bank = new(SessionPrincipalKind.Person, "event:101", "event", "101", true);

    [TestMethod]
    public async Task Only_admin_can_create_and_codes_are_normalized()
    {
        var store = new EventStore();
        var service = new EventCreationService(store);
        Assert.AreEqual(EventCreationStatus.Forbidden, (await service.CreateAsync(Bank, Guid.NewGuid(), "event")).Status);
        Assert.AreEqual(EventCreationStatus.InvalidInput, (await service.CreateAsync(Admin, Guid.Empty, "event")).Status);
        var created = await service.CreateAsync(Admin, Guid.NewGuid(), " e\u0301 ");
        var duplicate = await service.CreateAsync(Admin, Guid.NewGuid(), "é");
        Assert.AreEqual(EventCreationStatus.Created, created.Status);
        Assert.AreEqual("é", created.Event!.Code);
        Assert.AreEqual(EventCreationStatus.DuplicateCode, duplicate.Status);
        Assert.AreEqual(1, store.EventCount);
    }

    [TestMethod]
    public async Task Same_key_retries_return_original_result_and_different_request_conflicts()
    {
        var store = new EventStore();
        var service = new EventCreationService(store);
        var key = Guid.NewGuid();
        var first = await service.CreateAsync(Admin, key, "event");
        var replay = await service.CreateAsync(Admin, key, "event");
        var conflict = await service.CreateAsync(Admin, key, "other");
        Assert.IsTrue(replay.Replayed);
        Assert.AreEqual(first.Event, replay.Event);
        Assert.AreEqual(EventCreationStatus.IdempotencyConflict, conflict.Status);
        Assert.AreEqual(1, store.EventCount);
    }

    [TestMethod]
    public async Task Lost_response_requires_same_key_and_replays_committed_event()
    {
        var store = new EventStore { LoseNextResponse = true };
        var service = new EventCreationService(store);
        var key = Guid.NewGuid();
        var unknown = await service.CreateAsync(Admin, key, "event");
        var replay = await service.CreateAsync(Admin, key, "event");
        Assert.AreEqual(EventCreationStatus.OutcomeUnknown, unknown.Status);
        Assert.AreEqual(EventCreationStatus.Created, replay.Status);
        Assert.IsTrue(replay.Replayed);
        Assert.AreEqual(1, store.EventCount);
    }

    [TestMethod]
    public async Task Concurrent_event_codes_produce_one_creation()
    {
        var store = new EventStore();
        store.Pause(2);
        var service = new EventCreationService(store);
        var a = service.CreateAsync(Admin, Guid.NewGuid(), "event");
        var b = service.CreateAsync(Admin, Guid.NewGuid(), "event");
        await store.Arrived!.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.Release();
        var results = await Task.WhenAll(a, b);
        Assert.AreEqual(1, results.Count(result => result.Status == EventCreationStatus.Created));
        Assert.AreEqual(1, results.Count(result => result.Status == EventCreationStatus.DuplicateCode));
        Assert.AreEqual(1, store.EventCount);
    }

    private sealed class EventStore : IEventCreationStore
    {
        private readonly object sync = new();
        private readonly Dictionary<string, CreatedEvent> events = new(StringComparer.Ordinal);
        private readonly Dictionary<(string, Guid), (string Hash, EventCreationResult Result)> operations = new();
        private TaskCompletionSource? gate;
        private int remaining;
        public TaskCompletionSource? Arrived { get; private set; }
        public bool LoseNextResponse { get; set; }
        public int EventCount { get { lock (sync) return events.Count; } }

        public void Pause(int count)
        {
            remaining = count;
            gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Release() => gate!.SetResult();

        public async Task<EventCreationResult> CreateAsync(EventCreationRequest request, CancellationToken cancellationToken)
        {
            Task? wait = null;
            lock (sync)
            {
                if (remaining > 0)
                {
                    wait = gate!.Task;
                    if (--remaining == 0) Arrived!.SetResult();
                }
            }
            if (wait is not null) await wait.WaitAsync(cancellationToken);
            lock (sync)
            {
                var key = (request.ActorId, request.OperationKey);
                if (operations.TryGetValue(key, out var existing))
                    return existing.Hash == request.RequestHash
                        ? existing.Result with { Replayed = true }
                        : new EventCreationResult(EventCreationStatus.IdempotencyConflict);
                EventCreationResult result;
                if (events.ContainsKey(request.Code)) result = new(EventCreationStatus.DuplicateCode);
                else
                {
                    var created = new CreatedEvent(request.ProposedEventId, request.Code);
                    events.Add(request.Code, created);
                    result = new(EventCreationStatus.Created, created);
                }
                operations.Add(key, (request.RequestHash, result));
                if (!LoseNextResponse) return result;
                LoseNextResponse = false;
                return new(EventCreationStatus.OutcomeUnknown);
            }
        }
    }
}
