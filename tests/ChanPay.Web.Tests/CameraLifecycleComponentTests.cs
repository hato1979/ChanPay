using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using ChanPay.Web.Models;
using ChanPay.Web.Pages;
using ChanPay.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

#pragma warning disable BL0016 // Lifecycle test controls intentionally emulate JS interop.

namespace ChanPay.Web.Tests;

[TestClass]
public sealed class CameraLifecycleComponentTests
{
    private const string SessionKey = "chanpay.session";
    private const string PendingKey = "chanpay.pending-operation";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public async Task KioskManualLoginStopsCameraWhileStartIsPending()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var js = new LifecycleJsRuntime();
        var start = js.HoldNextStart();
        Configure<Kiosk>(context, new ComponentHttpHandler(KioskResponse), js: js);
        var cut = context.Render<Kiosk>();

        var startTask = cut.FindAll("button").Single(IsStartButton).ClickAsync(new());
        await Task.Yield();
        Assert.AreEqual(1, js.StartCalls);
        await cut.FindAll("input")[0].InputAsync("event-a");
        Assert.AreEqual(1, js.StopCalls, "最初の手入力でカメラを停止する必要があります。");
        await cut.FindAll("input")[1].InputAsync("haruko");
        await cut.FindAll("button").Single(b => b.TextContent == "見る").ClickAsync(new());

        Assert.AreEqual(2, js.StopCalls, "LoginManualは停止エラーを確認するため再停止します。");
        Assert.IsTrue(cut.Markup.Contains("haruko"));

        start.SetResult("カメラの起動は中止されました。");
        await startTask;
        cut.WaitForAssertion(() => Assert.IsFalse(cut.Markup.Contains("カメラの起動は中止されました。")));
    }

    [TestMethod]
    public async Task StoreTabChangeStopsPendingCameraStartWithoutShowingStaleError()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var js = new LifecycleJsRuntime();
        var start = js.HoldNextStart();
        Configure<Store>(context, new ComponentHttpHandler(StoreResponse), BusinessSession(), js);
        var cut = context.Render<Store>();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Markup.Contains("テストショップ")));

        await cut.FindAll("button").Single(b => b.TextContent == "決済").ClickAsync(new());
        var startTask = cut.FindAll("button").Single(IsStartButton).ClickAsync(new());
        await Task.Yield();
        Assert.AreEqual(1, js.StartCalls);

        await cut.FindAll("button").Single(b => b.TextContent == "給与").ClickAsync(new());

        Assert.AreEqual(1, js.StopCalls);
        Assert.IsTrue(cut.Markup.Contains("給与の振込先"));

        start.SetResult("カメラの起動は中止されました。");
        await startTask;
        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(cut.Markup.Contains("給与の振込先"));
            Assert.IsFalse(cut.Markup.Contains("カメラの起動は中止されました。"));
        });
    }

    [TestMethod]
    public async Task StoreManualInputStopsEarlierPendingCameraStart()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var js = new LifecycleJsRuntime();
        var start = js.HoldNextStart();
        var handler = new ComponentHttpHandler(StoreResponse);
        Configure<Store>(context, handler, BusinessSession(), js);
        var cut = context.Render<Store>();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Markup.Contains("テストショップ")));
        await cut.FindAll("button").Single(b => b.TextContent == "決済").ClickAsync(new());

        var startTask = cut.FindAll("button").Single(IsStartButton).ClickAsync(new());
        await Task.Yield();
        Assert.AreEqual(1, js.StartCalls);
        var staleVersion = js.LastStartVersion;

        await cut.FindAll("input")[0].InputAsync("e");
        Assert.AreEqual(1, js.StopCalls, "最初の手入力でカメラを停止する必要があります。");
        Assert.AreEqual("e", cut.FindAll("input")[0].GetAttribute("value"));

        await cut.InvokeAsync(() => cut.Instance.OnQrScanned(
            "{\"v\":1,\"eventCode\":\"stale-event\",\"nickname\":\"stale-user\"}", staleVersion));
        Assert.AreEqual("e", cut.FindAll("input")[0].GetAttribute("value"));
        Assert.AreEqual(string.Empty, cut.FindAll("input")[1].GetAttribute("value"));

        await cut.FindAll("input")[0].InputAsync("event-a");
        await cut.FindAll("input")[1].InputAsync("haruko");
        await cut.FindAll("button").Single(b => b.TextContent == "お客さんを確認").ClickAsync(new());

        cut.WaitForAssertion(() => Assert.IsTrue(cut.Markup.Contains("haruko")));
        Assert.AreEqual(1, js.StopCalls);
        Assert.AreEqual("payment-target", handler.LastPathSegment);

        start.SetResult(null);
        await startTask;
        cut.WaitForAssertion(() => Assert.IsTrue(cut.Markup.Contains("お客さんを確認しました。")));
    }

    [TestMethod]
    public async Task StaleKioskQrCallbackDoesNotReplaceManualLogin()
    {
        await using var context = new BunitContext();
        var js = new LifecycleJsRuntime();
        var start = js.HoldNextStart();
        var handler = new ComponentHttpHandler(KioskResponse);
        Configure<Kiosk>(context, handler, js: js);
        var cut = context.Render<Kiosk>();

        var startTask = cut.FindAll("button").Single(IsStartButton).ClickAsync(new());
        await Task.Yield();
        var staleVersion = js.LastStartVersion;
        await cut.FindAll("input")[0].InputAsync("event-a");
        Assert.AreEqual(1, js.StopCalls, "最初の手入力でカメラを停止する必要があります。");
        await cut.InvokeAsync(() => cut.Instance.OnQrScanned(
            "{\"v\":1,\"eventCode\":\"stale-event\",\"nickname\":\"stale-user\"}", staleVersion));
        Assert.AreEqual("event-a", cut.FindAll("input")[0].GetAttribute("value"));
        Assert.AreEqual(string.Empty, cut.FindAll("input")[1].GetAttribute("value"));

        await cut.FindAll("input")[1].InputAsync("manual-user");
        await cut.FindAll("button").Single(b => b.TextContent == "見る").ClickAsync(new());
        Assert.AreEqual(2, js.StopCalls, "LoginManualは停止エラーを確認するため再停止します。");
        var sessionRequests = handler.RequestPaths.Count(path => path.EndsWith("/sessions", StringComparison.Ordinal));
        cut.Instance.OnQrFailed("古いQRエラー", staleVersion);

        cut.WaitForAssertion(() => Assert.IsTrue(cut.Markup.Contains("haruko")));
        Assert.AreEqual(sessionRequests, handler.RequestPaths.Count(path => path.EndsWith("/sessions", StringComparison.Ordinal)));
        Assert.IsFalse(cut.Markup.Contains("古いQRエラー"));
        start.SetResult("cancelled");
        await startTask;
    }

    [TestMethod]
    public async Task StoreStaleQrCallbackCannotEnableRestartWhileStopIsPending()
    {
        await using var context = new BunitContext();
        var js = new LifecycleJsRuntime();
        Configure<Store>(context, new ComponentHttpHandler(StoreResponse), BusinessSession(), js);
        var cut = context.Render<Store>();
        await cut.FindAll("button").Single(b => b.TextContent == "決済").ClickAsync(new());
        await cut.FindAll("button").Single(IsStartButton).ClickAsync(new());
        var startedVersion = js.LastStartVersion;
        var stop = js.HoldNextStop();

        var stopTask = cut.FindAll("button").Single(b => b.TextContent == "給与").ClickAsync(new());
        await Task.Yield();
        await cut.FindAll("button").Single(b => b.TextContent == "決済").ClickAsync(new());
        await cut.InvokeAsync(() => cut.Instance.OnQrFailed("古いQRエラー", startedVersion));

        var restart = cut.FindAll("button").Single(IsStartButton);
        Assert.IsTrue(restart.HasAttribute("disabled"));
        Assert.IsFalse(cut.Markup.Contains("古いQRエラー"));

        stop.SetResult(null);
        await stopTask;
        Assert.IsFalse(cut.FindAll("button").Single(IsStartButton).HasAttribute("disabled"));
    }

    private static bool IsStartButton(AngleSharp.Dom.IElement button) =>
        button.TextContent is "QRコードを読む" or "カメラでQRを読む";

    private static void Configure<TComponent>(BunitContext context, ComponentHttpHandler handler, SessionResponse? storedSession = null, LifecycleJsRuntime? js = null)
        where TComponent : class, Microsoft.AspNetCore.Components.IComponent
    {
        js ??= new LifecycleJsRuntime();
        if (storedSession is not null) js.SetStored(SessionKey, JsonSerializer.Serialize(storedSession, JsonOptions));
        var session = new SessionState(js);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/api/v1/") };
        context.Services.AddSingleton(session);
        context.Services.AddSingleton(new ApiClient(http, session, js));
        context.Services.AddSingleton(new BrowserInterop(js));
    }

    private static HttpResponseMessage KioskResponse(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/sessions", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, new SessionResponse("person-token", DateTimeOffset.UtcNow.AddHours(1).UtcDateTime,
                new Principal("person", "202", "event-a", false)));
        if (path.EndsWith("/transactions", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, new Page<TransactionResponse>(Array.Empty<TransactionResponse>(), null));
        if (path.Contains("/accounts/", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, new AccountResponse("202", "event-a", "person", "haruko", "3000"));
        return Json(HttpStatusCode.NoContent, new { });
    }

    private static HttpResponseMessage StoreResponse(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/accounts/101", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, new AccountResponse("101", "event-a", "business", "テストショップ", "1000"));
        if (path.EndsWith("/payment-target", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, new TargetResponse("202", "haruko"));
        if (path.EndsWith("/transactions", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, new Page<TransactionResponse>([], null));
        return Json(HttpStatusCode.NotFound, new ApiErrorEnvelope(new ApiError("NOT_FOUND", "見つかりません", null, null)));
    }

    private static SessionResponse BusinessSession() =>
        new("business-token", DateTimeOffset.UtcNow.AddHours(1).UtcDateTime,
            new Principal("business", "101", "event-a", false));

    private static HttpResponseMessage Json(HttpStatusCode status, object value) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value, value.GetType(), JsonOptions), Encoding.UTF8, "application/json") };

    private sealed class ComponentHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> RequestPaths { get; } = [];
        public string? LastPathSegment { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestPaths.Add(request.RequestUri!.AbsolutePath);
            LastPathSegment = request.RequestUri!.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault();
            return Task.FromResult(responder(request));
        }
    }
}
