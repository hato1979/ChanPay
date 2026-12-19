using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ChanPay.Web.Models;
using ChanPay.Web.Services;
using ChanPay.Web.Pages;
using Microsoft.JSInterop;

namespace ChanPay.Web.Tests;

[TestClass]
public sealed class ApiClientTests
{
    private const string PendingKey = "chanpay.pending-operation";
    private const string SessionKey = "chanpay.session";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public async Task PaymentLookupResultIsDiscardedWhenIdentityChangesDuringRequest()
    {
        var guard = new Store.PaymentLookupGuard();
        var lookup = guard.Begin("event-a", "before");
        var requestCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = Task.Run(async () =>
        {
            await requestCompleted.Task;
            return new TargetResponse("501", "変更前の相手");
        });

        guard.ChangeInput();
        var newEventCode = "event-b";
        var newNickname = "after";
        requestCompleted.SetResult();
        await request;

        Assert.IsFalse(guard.IsCurrent(lookup, newEventCode, newNickname));
        Assert.IsFalse(guard.TrySnapshotCurrent(newEventCode, newNickname, out _));
    }

    [TestMethod]
    public void SalaryNumberChangeClearsPreviouslyLookedUpTargetAndConfirmation()
    {
        var draft = new SalaryTransferDraft { Number = "101" };
        draft.SetTarget(new("101", "先ほどの人"));
        draft.Amount = "10";
        Assert.IsTrue(draft.TryConfirm());

        draft.Number = "102";

        Assert.IsNull(draft.Target);
        Assert.IsFalse(draft.Confirmed);
        Assert.IsFalse(draft.CanSubmit);
    }

    [TestMethod]
    public async Task SessionStorageWriteFailureDoesNotLeaveSessionInMemory()
    {
        var js = new FakeJsRuntime { FailSetItem = true };
        var state = new SessionState(js);
        var saved = await state.SetAsync(TestSession("event-a", "501"));

        Assert.IsFalse(saved);
        Assert.IsNull(state.Current);
        Assert.IsFalse(state.LastError!.Contains("501"));
    }

    [TestMethod]
    [DataRow("unknown")]
    [DataRow("succeeded")]
    public async Task UnresolvedOperationStateRemainsPending(string stateValue)
    {
        var js = new FakeJsRuntime();
        var sessionState = new SessionState(js);
        await sessionState.SetAsync(TestSession("event-a", "501"));
        var pending = PendingFor(sessionState.Current!);
        js.Values[PendingKey] = JsonSerializer.Serialize(pending, JsonOptions);
        var body = stateValue == "succeeded"
            ? "{\"state\":\"succeeded\",\"httpStatus\":201,\"result\":null}"
            : "{\"state\":\"unexpected\",\"httpStatus\":200,\"result\":null}";
        var api = CreateApi(js, sessionState, JsonResponse(HttpStatusCode.OK, body));

        var result = await api.CheckOperationAsync<TransferResult>(pending.Key);

        Assert.AreEqual(ApiOutcome.Unknown, result.Outcome);
        Assert.IsTrue(js.Values.ContainsKey(PendingKey));
    }

    [TestMethod]
    [DataRow(408)]
    [DataRow(429)]
    [DataRow(503)]
    public async Task TransientOperationCheckKeepsPending(int status)
    {
        var js = new FakeJsRuntime();
        var sessionState = new SessionState(js);
        await sessionState.SetAsync(TestSession("event-a", "501"));
        var pending = PendingFor(sessionState.Current!);
        js.Values[PendingKey] = JsonSerializer.Serialize(pending, JsonOptions);
        var api = CreateApi(js, sessionState, JsonResponse((HttpStatusCode)status, "{\"error\":{\"code\":\"TEMPORARY_FAILURE\",\"message\":\"サーバー側で一時的な問題です。\",\"field\":null,\"requestId\":null}}"));

        var result = await api.CheckOperationAsync<TransferResult>(pending.Key);

        Assert.AreEqual(ApiOutcome.Unknown, result.Outcome);
        Assert.IsTrue(js.Values.ContainsKey(PendingKey));
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    public async Task RetryWithExpiredOrRevokedAuthorizationKeepsPending(int status)
    {
        var js = new FakeJsRuntime();
        var sessionState = new SessionState(js);
        await sessionState.SetAsync(TestSession("event-a", "501"));
        var pending = PendingFor(sessionState.Current!);
        js.Values[PendingKey] = JsonSerializer.Serialize(pending, JsonOptions);
        var api = CreateApi(js, sessionState, JsonResponse((HttpStatusCode)status, "{\"error\":null}"));

        var result = await api.RetryPendingAsync<TransferResult>();

        Assert.AreEqual(ApiOutcome.Unknown, result.Outcome);
        Assert.IsTrue(js.Values.ContainsKey(PendingKey));
    }

    [TestMethod]
    public async Task InvalidOperationCheckResponseDoesNotResolveOrDiscardPending()
    {
        var js = new FakeJsRuntime();
        var sessionState = new SessionState(js);
        await sessionState.SetAsync(TestSession("event-a", "501"));
        var pending = PendingFor(sessionState.Current!);
        js.Values[PendingKey] = JsonSerializer.Serialize(pending, JsonOptions);
        var api = CreateApi(js, sessionState, JsonResponse(HttpStatusCode.BadRequest, "{\"error\":null}"));

        var result = await api.CheckOperationAsync<TransferResult>(pending.Key);

        Assert.AreEqual(ApiOutcome.Unknown, result.Outcome);
        Assert.IsTrue(js.Values.ContainsKey(PendingKey));
        StringAssert.Contains(result.Message!, "400");
    }

    [TestMethod]
    public async Task OperationCheckCommunicationFailureKeepsPendingForSameKey()
    {
        var js = new FakeJsRuntime();
        var sessionState = new SessionState(js);
        await sessionState.SetAsync(TestSession("event-a", "501"));
        var pending = PendingFor(sessionState.Current!);
        js.Values[PendingKey] = JsonSerializer.Serialize(pending, JsonOptions);
        var handler = new StubHttpHandler(_ => throw new HttpRequestException("network details must not be shown"));
        var api = new ApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://example.test/api/v1/") }, sessionState, js);

        var result = await api.CheckOperationAsync<TransferResult>(pending.Key);

        Assert.AreEqual(ApiOutcome.Unknown, result.Outcome);
        Assert.IsTrue(js.Values.ContainsKey(PendingKey));
        Assert.IsFalse(result.Message!.Contains("network details"));
    }

    [TestMethod]
    public async Task ConfirmedOperationStorageCleanupFailureBlocksRetryAndKeepsKey()
    {
        var js = new FakeJsRuntime { FailRemoveItem = true };
        var sessionState = new SessionState(js);
        await sessionState.SetAsync(TestSession("event-a", "501"));
        var pending = PendingFor(sessionState.Current!);
        js.Values[PendingKey] = JsonSerializer.Serialize(pending, JsonOptions);
        const string body = "{\"state\":\"succeeded\",\"httpStatus\":201,\"result\":{\"transactionId\":\"tx\",\"amount\":\"1\",\"source\":{\"number\":\"501\",\"name\":\"元\"},\"destination\":{\"number\":\"502\",\"name\":\"先\"}}}";
        var api = CreateApi(js, sessionState, JsonResponse(HttpStatusCode.OK, body));

        var result = await api.CheckOperationAsync<TransferResult>(pending.Key);

        Assert.AreEqual(ApiOutcome.Unknown, result.Outcome);
        Assert.IsFalse(result.CanRetry);
        Assert.IsTrue(js.Values.ContainsKey(PendingKey));
        Assert.IsFalse(result.Message!.Contains("tx"));
    }

    [TestMethod]
    public async Task DifferentPrincipalCannotInspectOrRetryPendingOperation()
    {
        var js = new FakeJsRuntime();
        var state = new SessionState(js);
        var original = TestSession("event-a", "501");
        await state.SetAsync(original);
        var pending = PendingFor(original);
        js.Values[PendingKey] = JsonSerializer.Serialize(pending, JsonOptions);
        await state.SetAsync(TestSession("event-b", "701"));
        var handler = new StubHttpHandler(_ => throw new AssertFailedException("別主体のAPI照会は送信されてはいけません。"));
        var api = new ApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://example.test/api/v1/") }, state, js);

        Assert.IsFalse(await api.CanStartSessionAsync(state.Current!));
        Assert.IsNull(await api.GetPendingForCurrentAsync());
        var result = await api.RetryPendingAsync<TransferResult>();

        Assert.AreEqual(ApiOutcome.Rejected, result.Outcome);
        Assert.AreEqual(0, handler.RequestCount);
        Assert.IsTrue(js.Values.ContainsKey(PendingKey));
    }

    private static ApiClient CreateApi(FakeJsRuntime js, SessionState state, HttpResponseMessage response)
    {
        var handler = new StubHttpHandler(_ => response);
        return new ApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://example.test/api/v1/") }, state, js);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static PendingOperation PendingFor(SessionResponse session) =>
        new(ApiClient.ActorId(session), "POST", "events/event-a/payments", "{}", Guid.NewGuid().ToString(), "未確定操作");

    private static SessionResponse TestSession(string eventId, string number) =>
        new("token-ignored", DateTime.UtcNow.AddHours(1), new Principal("business", number, eventId, false));

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(responder(request));
        }
    }

    #pragma warning disable BL0016 // Test double intentionally forwards to the cancellable overload.
    private sealed class FakeJsRuntime : IJSRuntime
    {
        public Dictionary<string, string> Values { get; } = [];
        public bool FailSetItem { get; init; }
        public bool FailRemoveItem { get; init; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "sessionStorage.getItem")
                return ValueTask.FromResult(Values.TryGetValue((string)args![0]!, out var value) ? (TValue)(object)value : default!);
            if (identifier == "sessionStorage.setItem")
            {
                if (FailSetItem) throw new JSException("storage failed");
                Values[(string)args![0]!] = (string)args[1]!;
                return ValueTask.FromResult(default(TValue)!);
            }
            if (identifier == "sessionStorage.removeItem")
            {
                if (FailRemoveItem) throw new JSException("storage failed");
                Values.Remove((string)args![0]!);
                return ValueTask.FromResult(default(TValue)!);
            }
            throw new JSException("unexpected JavaScript call");
        }
    }
#pragma warning restore BL0016
}
