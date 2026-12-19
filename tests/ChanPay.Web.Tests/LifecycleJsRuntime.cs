using Microsoft.JSInterop;

#pragma warning disable BL0016 // Test double intentionally implements JS interop timing.

namespace ChanPay.Web.Tests;

internal sealed class LifecycleJsRuntime : IJSRuntime
{
    private readonly Dictionary<string, string> values = [];
    private readonly Queue<TaskCompletionSource<string?>> starts = [];
    private readonly Queue<TaskCompletionSource<object?>> stops = [];

    public int StartCalls { get; private set; }
    public int StopCalls { get; private set; }
    public int LastStartVersion { get; private set; }

    public TaskCompletionSource<string?> HoldNextStart()
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        starts.Enqueue(completion);
        return completion;
    }

    public TaskCompletionSource<object?> HoldNextStop()
    {
        var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        stops.Enqueue(completion);
        return completion;
    }

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
        InvokeAsync<TValue>(identifier, CancellationToken.None, args);

    public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        switch (identifier)
        {
            case "chanpay.startQr":
                StartCalls++;
                LastStartVersion = (int)args![2]!;
                var started = starts.TryDequeue(out var start)
                    ? await start.Task.WaitAsync(cancellationToken)
                    : null;
                return (TValue)(object?)started!;
            case "chanpay.stopQr":
                StopCalls++;
                if (stops.TryDequeue(out var stop)) await stop.Task.WaitAsync(cancellationToken);
                return default!;
            case "sessionStorage.getItem":
                return values.TryGetValue((string)args![0]!, out var value)
                    ? (TValue)(object)value
                    : default!;
            case "sessionStorage.setItem":
                values[(string)args![0]!] = (string)args[1]!;
                return default!;
            case "sessionStorage.removeItem":
                values.Remove((string)args![0]!);
                return default!;
            default:
                return default!;
        }
    }

    public void SetStored(string key, string value) => values[key] = value;
}
