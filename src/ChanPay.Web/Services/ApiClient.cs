using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ChanPay.Web.Models;
using Microsoft.JSInterop;

namespace ChanPay.Web.Services;

public enum ApiOutcome { Success, Rejected, Unknown }
public sealed record ApiResult<T>(ApiOutcome Outcome, T? Value = default, string? Message = null, int? HttpStatus = null, bool CanRetry = true);
public sealed record PendingOperation(string ActorId, string Method, string Path, string Body, string Key, string Description);

public sealed class ApiClient
{
    private const string PendingKey = "chanpay.pending-operation";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient http;
    private readonly SessionState session;
    private readonly IJSRuntime js;

    public ApiClient(HttpClient http, SessionState session, IJSRuntime js)
    {
        this.http = http;
        this.session = session;
        this.js = js;
    }

    public async Task<ApiResult<SessionResponse>> LoginAsync(SessionRequest request) =>
        await SendAsync<SessionResponse>("sessions", request, requiresSession: false);

    public async Task<bool> CanStartSessionAsync(SessionResponse candidate) =>
        await GetPendingAsync() is not { } pending || pending.ActorId == ActorId(candidate);

    public static string ActorId(SessionResponse response) =>
        response.Principal.Kind == "admin"
            ? "admin"
            : $"{response.Principal.EventId}:{response.Principal.Number}";

    public async Task<ApiResult<T>> GetAsync<T>(string path) => await SendAsync<T>(HttpMethod.Get, path, null, true);

    public async Task<ApiResult<Page<T>>> GetPageAsync<T>(string path, string? cursor = null)
    {
        var request = CreateRequest(HttpMethod.Get, path);
        if (cursor is not null) request.Headers.Add("Continuation-Token", cursor);
        try
        {
            var response = await http.SendAsync(request);
            return response.IsSuccessStatusCode
                ? new(ApiOutcome.Success, await response.Content.ReadFromJsonAsync<Page<T>>(JsonOptions), HttpStatus: (int)response.StatusCode)
                : await ErrorAsync<Page<T>>(response);
        }
        catch (HttpRequestException) { return new(ApiOutcome.Unknown, Message: "一覧を読み込めません。通信状態を確認してください。"); }
        catch (TaskCanceledException) { return new(ApiOutcome.Unknown, Message: "一覧の読み込みがタイムアウトしました。"); }
        catch (JsonException) { return new(ApiOutcome.Unknown, Message: "一覧の応答形式を確認できません。"); }
    }

    public async Task<ApiResult<T>> PostAsync<T>(string path, object body) => await SendAsync<T>(HttpMethod.Post, path, JsonSerializer.Serialize(body, body.GetType(), JsonOptions), true);

    public async Task<ApiResult<T>> PatchAsync<T>(string path, object body, string description) => await MutateAsync<T>(HttpMethod.Patch, path, body, description);

    public async Task<ApiResult<T>> MutateAsync<T>(string path, object body, string description) => await MutateAsync<T>(HttpMethod.Post, path, body, description);

    public async Task<ApiResult<T>> MutateAsync<T>(HttpMethod method, string path, object body, string description)
    {
        var actorId = CurrentActorId(session.Current);
        if (actorId is null)
            return new(ApiOutcome.Unknown, Message: "利用者を確認できないため送信していません。再度ログインしてください。");
        PendingOperation? existing;
        try { existing = await GetPendingAsync(); }
        catch (InvalidOperationException) { return new(ApiOutcome.Unknown, Message: "未確定の操作を端末内で確認できないため送信していません。"); }
        if (existing is not null)
            return new(ApiOutcome.Unknown, Message: existing.ActorId == actorId
                ? "未確定の操作があります。新しく操作せず、結果確認か同じ操作キーでの再試行をしてください。"
                : "別の利用者の未確定操作が端末に残っています。その利用者で結果を確認してください。");
        var json = JsonSerializer.Serialize(body, body.GetType(), JsonOptions);
        var pending = new PendingOperation(actorId, method.Method, path, json, Guid.NewGuid().ToString(), description);
        try { await SavePendingAsync(pending); }
        catch (InvalidOperationException) { return new(ApiOutcome.Unknown, Message: "操作内容を端末に保存できないため送信していません。"); }
        return await SendPendingAsync<T>(method, pending);
    }

    public async Task<PendingOperation?> GetPendingAsync()
    {
        try
        {
            var json = await js.InvokeAsync<string?>("sessionStorage.getItem", PendingKey);
            return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<PendingOperation>(json, JsonOptions);
        }
        catch (JSException ex) { throw new InvalidOperationException("未確定操作の読み取りに失敗しました。", ex); }
        catch (JsonException ex) { throw new InvalidOperationException("未確定操作の形式を確認できません。", ex); }
    }

    public async Task<PendingOperation?> GetPendingForCurrentAsync()
    {
        var pending = await GetPendingAsync();
        return pending is not null && pending.ActorId == CurrentActorId(session.Current) ? pending : null;
    }

    public async Task<ApiResult<T>> RetryPendingAsync<T>(HttpMethod? method = null)
    {
        var pending = await GetPendingForCurrentAsync();
        if (pending is null)
            return new(ApiOutcome.Rejected, Message: "この利用者が再試行できる未確定の操作はありません。別の利用者の操作情報には触れません。");
        return await SendPendingAsync<T>(method ?? new HttpMethod(pending.Method), pending);
    }

    public async Task<ApiResult<T>> CheckOperationAsync<T>(string key)
    {
        var pending = await GetPendingForCurrentAsync();
        if (pending is null || pending.Key != key)
            return new(ApiOutcome.Rejected, Message: "この利用者の未確定操作ではないため、結果を照会しません。");

        var request = CreateRequest(HttpMethod.Get, "operations/current");
        request.Headers.Add("Idempotency-Key", key);
        try
        {
            var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return new(ApiOutcome.Unknown, Message: "結果照会の認可を確認できません。再ログインして同じ操作キーで確認してください。", HttpStatus: (int)response.StatusCode);
                var error = await ErrorAsync<T>(response, notFoundUnknown: true);
                return error.Outcome == ApiOutcome.Unknown
                    ? error
                    : error with { Outcome = ApiOutcome.Unknown, Message = error.Message + " 操作結果は未確定のため、操作キーを保持します。" };
            }

            OperationResponse? operation;
            try { operation = await response.Content.ReadFromJsonAsync<OperationResponse>(JsonOptions); }
            catch (JsonException) { return new(ApiOutcome.Unknown, Message: "結果応答の形式を確認できません。未確定のまま保持しています。", HttpStatus: (int)response.StatusCode); }

            if (operation is null || operation.State == "pending")
                return new(ApiOutcome.Unknown, Message: "処理中です。成功とはまだ確定していません。", HttpStatus: (int)response.StatusCode);

            if (operation.State == "succeeded")
            {
                if (operation.Result is not JsonElement result || result.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    return new(ApiOutcome.Unknown, Message: "サーバーが成功と示しましたが結果内容を確認できません。未確定として保持します。", HttpStatus: operation.HttpStatus);
                T? value;
                try { value = result.Deserialize<T>(JsonOptions); }
                catch (JsonException) { return new(ApiOutcome.Unknown, Message: "サーバーの結果内容を解釈できません。未確定として保持します。", HttpStatus: operation.HttpStatus); }
                var cleanupError = await ClearPendingAsync();
                if (cleanupError is not null)
                    return new(ApiOutcome.Unknown, value, $"操作は確定しましたが、{cleanupError} 画面を閉じず、再度結果を確認してください。", operation.HttpStatus, false);
                return new(ApiOutcome.Success, value, HttpStatus: operation.HttpStatus);
            }

            if (operation.State != "rejected")
                return new(ApiOutcome.Unknown, Message: "サーバーから未知の操作状態を受信しました。未確定として保持します。", HttpStatus: operation.HttpStatus);

            var rejectedCleanupError = await ClearPendingAsync();
            if (rejectedCleanupError is not null)
                return new(ApiOutcome.Unknown, Message: $"操作は拒否されましたが、{rejectedCleanupError}", HttpStatus: operation.HttpStatus, CanRetry: false);
            return new(ApiOutcome.Rejected, Message: "この操作はサーバー側で拒否されました。", HttpStatus: operation.HttpStatus);
        }
        catch (HttpRequestException)
        {
            return new(ApiOutcome.Unknown, Message: "通信断のため結果を確認できません。操作キーと内容を保持しています。");
        }
        catch (TaskCanceledException)
        {
            return new(ApiOutcome.Unknown, Message: "タイムアウトのため結果を確認できません。操作キーと内容を保持しています。");
        }
    }

    public async Task DeleteSessionAsync(bool clearLocal = true, SessionResponse? sessionOverride = null)
    {
        try
        {
            var request = CreateRequest(HttpMethod.Delete, "sessions/current", sessionOverride is null);
            if (sessionOverride is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionOverride.SessionToken);
            await http.SendAsync(request);
        }
        catch (HttpRequestException)
        {
            // Local cleanup still prevents continued use of a revoked or unpersistable token.
        }
        catch (TaskCanceledException)
        {
            // The server result is uncertain, but local cleanup is still required.
        }
        finally
        {
            if (clearLocal) await session.ClearAsync();
        }
    }

    public async Task<ApiResult<byte[]>> GetPdfAsync(string path)
    {
        var request = CreateRequest(HttpMethod.Get, path);
        try
        {
            var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode)
                return new(ApiOutcome.Success, await response.Content.ReadAsByteArrayAsync(), HttpStatus: (int)response.StatusCode);
            return await ErrorAsync<byte[]>(response);
        }
        catch (HttpRequestException)
        {
            return new(ApiOutcome.Unknown, Message: "PDFを取得できません。通信状態を確認してください。");
        }
        catch (TaskCanceledException)
        {
            return new(ApiOutcome.Unknown, Message: "PDFの取得がタイムアウトしました。");
        }
    }

    public async Task<string?> ClearPendingAsync()
    {
        try { await js.InvokeVoidAsync("sessionStorage.removeItem", PendingKey); return null; }
        catch (JSException) { return "端末内の未確定操作情報を消せませんでした。"; }
    }

    private async Task<ApiResult<T>> SendPendingAsync<T>(HttpMethod method, PendingOperation pending)
    {
        var request = CreateRequest(method, pending.Path);
        request.Headers.Add("Idempotency-Key", pending.Key);
        request.Content = new StringContent(pending.Body, System.Text.Encoding.UTF8, "application/json");
        try
        {
            var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                return new(ApiOutcome.Unknown, Message: "処理中です。結果を確認するまで成功と表示しません。", HttpStatus: 202);
            }
            if (response.IsSuccessStatusCode)
            {
                T? result;
                try { result = await response.Content.ReadFromJsonAsync<T>(JsonOptions); }
                catch (JsonException) { return new(ApiOutcome.Unknown, Message: "成功応答の内容を解釈できません。操作キーを保持して結果を確認してください。", HttpStatus: (int)response.StatusCode); }
                if (result is null)
                    return new(ApiOutcome.Unknown, Message: "成功応答に結果がありません。操作キーを保持して結果を確認してください。", HttpStatus: (int)response.StatusCode);
                var cleanupError = await ClearPendingAsync();
                if (cleanupError is not null)
                    return new(ApiOutcome.Unknown, result, $"操作は確定しましたが、{cleanupError} 新しい操作を開始しないでください。", (int)response.StatusCode, false);
                return new(ApiOutcome.Success, result, HttpStatus: (int)response.StatusCode);
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new(ApiOutcome.Unknown, Message: "認可を確認できません。再ログインして同じ操作キーで結果を確認してください。", HttpStatus: (int)response.StatusCode);

            var error = await ErrorAsync<T>(response);
            if (error.Outcome != ApiOutcome.Rejected) return error;
            var rejectedCleanupError = await ClearPendingAsync();
            return rejectedCleanupError is null
                ? error
                : new(ApiOutcome.Unknown, Message: $"操作は拒否されましたが、{rejectedCleanupError}", HttpStatus: error.HttpStatus, CanRetry: false);
        }
        catch (HttpRequestException)
        {
            return new(ApiOutcome.Unknown, Message: "通信結果を確認できません。同じ操作キーで結果確認または再試行してください。");
        }
        catch (TaskCanceledException)
        {
            return new(ApiOutcome.Unknown, Message: "通信がタイムアウトしました。同じ操作キーで結果確認または再試行してください。");
        }
    }

    private async Task<ApiResult<T>> SendAsync<T>(string path, object body, bool requiresSession = true) =>
        await SendAsync<T>(HttpMethod.Post, path, JsonSerializer.Serialize(body, body.GetType(), JsonOptions), requiresSession);

    private async Task<ApiResult<T>> SendAsync<T>(HttpMethod method, string path, string? json, bool requiresSession = true)
    {
        var request = CreateRequest(method, path, requiresSession);
        if (json is not null) request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        try
        {
            var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                var value = response.StatusCode == HttpStatusCode.NoContent ? default : await response.Content.ReadFromJsonAsync<T>(JsonOptions);
                return new(ApiOutcome.Success, value, HttpStatus: (int)response.StatusCode);
            }
            return await ErrorAsync<T>(response);
        }
        catch (HttpRequestException)
        {
            return new(ApiOutcome.Unknown, Message: "サーバーへ接続できないため、結果を確認できません。");
        }
        catch (TaskCanceledException)
        {
            return new(ApiOutcome.Unknown, Message: "通信がタイムアウトしたため、結果を確認できません。");
        }
        catch (JsonException)
        {
            return new(ApiOutcome.Unknown, Message: "サーバーの応答形式を確認できません。");
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, bool requiresSession = true)
    {
        var request = new HttpRequestMessage(method, path);
        if (requiresSession && session.Current is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Current.SessionToken);
        return request;
    }

    private async Task<ApiResult<T>> ErrorAsync<T>(HttpResponseMessage response, bool notFoundUnknown = false)
    {
        ApiErrorEnvelope? envelope = null;
        try { envelope = await response.Content.ReadFromJsonAsync<ApiErrorEnvelope>(JsonOptions); }
        catch (JsonException) { }
        catch (NotSupportedException) { }
        var message = envelope?.Error?.Message ?? $"操作できませんでした（HTTP {(int)response.StatusCode}）。";
        if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500 || (notFoundUnknown && response.StatusCode == HttpStatusCode.NotFound))
            return new(ApiOutcome.Unknown, Message: message + " 結果はまだ確定していません。操作キーを保持します。", HttpStatus: (int)response.StatusCode);
        return new(ApiOutcome.Rejected, Message: $"{message} [{envelope?.Error?.Code ?? ((int)response.StatusCode).ToString()}]", HttpStatus: (int)response.StatusCode);
    }

    private static string? CurrentActorId(SessionResponse? response) => response is null ? null : ActorId(response);

    private async Task SavePendingAsync(PendingOperation pending)
    {
        try { await js.InvokeVoidAsync("sessionStorage.setItem", PendingKey, JsonSerializer.Serialize(pending, JsonOptions)); }
        catch (JSException ex) { throw new InvalidOperationException("操作内容の保存に失敗しました。", ex); }
    }
}
