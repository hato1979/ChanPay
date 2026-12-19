using Microsoft.JSInterop;

namespace ChanPay.Web.Services;

public sealed class BrowserInterop(IJSRuntime js)
{
    public async Task<string?> StartQrAsync<T>(string videoId, DotNetObjectReference<T> reference, int version) where T : class
    {
        try { return await js.InvokeAsync<string?>("chanpay.startQr", videoId, reference, version); }
        catch (JSException) { return "QR読取機能を開始できませんでした。手入力を使ってください。"; }
    }

    public async Task<string?> StopQrAsync()
    {
        try { await js.InvokeVoidAsync("chanpay.stopQr"); return null; }
        catch (JSException) { return "カメラを停止できませんでした。ページを閉じてください。"; }
    }

    public async Task<string?> PlaySuccessAsync()
    {
        try { return await js.InvokeAsync<string?>("chanpay.playSuccess"); }
        catch (JSException) { return "音声を再生できませんでした。"; }
    }

    public async Task<string?> ShowPdfAsync(byte[] bytes, string iframeId)
    {
        try { return await js.InvokeAsync<string?>("chanpay.showPdf", Convert.ToBase64String(bytes), iframeId); }
        catch (JSException) { return "PDFを表示できませんでした。"; }
    }

    public async Task<string?> ClearPdfAsync(string iframeId)
    {
        try { await js.InvokeVoidAsync("chanpay.clearPdf", iframeId); return null; }
        catch (JSException) { return "PDF表示を閉じられませんでした。"; }
    }
}
