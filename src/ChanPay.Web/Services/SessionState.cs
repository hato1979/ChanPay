using ChanPay.Web.Models;
using Microsoft.JSInterop;
using System.Text.Json;

namespace ChanPay.Web.Services;

public sealed class SessionState(IJSRuntime js)
{
    private const string SessionKey = "chanpay.session";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public SessionResponse? Current { get; private set; }
    public string? LastError { get; private set; }

    public async Task RestoreAsync()
    {
        try
        {
            var json = await js.InvokeAsync<string?>("sessionStorage.getItem", SessionKey);
            Current = string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<SessionResponse>(json, JsonOptions);
            if (Current?.ExpiresAt <= DateTimeOffset.UtcNow)
                await ClearAsync();
        }
        catch (JSException)
        {
            LastError = "端末内の利用情報を復元できませんでした。";
            Current = null;
        }
        catch (JsonException)
        {
            LastError = "端末内の利用情報の形式を確認できませんでした。";
            Current = null;
        }
    }

    public async Task<bool> SetAsync(SessionResponse session)
    {
        try
        {
            await js.InvokeVoidAsync("sessionStorage.setItem", SessionKey, JsonSerializer.Serialize(session, JsonOptions));
            Current = session;
            LastError = null;
            return true;
        }
        catch (JSException)
        {
            Current = null;
            LastError = "利用情報を端末内に保存できません。セキュリティのため利用を開始していません。";
            return false;
        }
    }

    public async Task<bool> ClearAsync()
    {
        Current = null;
        try
        {
            await js.InvokeVoidAsync("sessionStorage.removeItem", SessionKey);
            LastError = null;
            return true;
        }
        catch (JSException)
        {
            LastError = "端末内の利用情報を消せませんでした。";
            return false;
        }
    }
}
