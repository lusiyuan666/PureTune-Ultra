namespace CloudLitePlayer.Services;

// 在 UI 线程排队。合并唤醒和联网通知，请求途中再次联网则在完成后补一次。
internal sealed class SessionCheckQueue(Func<CancellationToken, Task> check, TimeSpan debounce) : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private Task _pending = Task.CompletedTask;
    private bool _running, _again;

    public Task RequestAsync()
    {
        if (_lifetime.IsCancellationRequested) return Task.CompletedTask;
        if (_running) _again = true;
        if (_pending.IsCompleted) _pending = RunAsync(_lifetime.Token);
        return _pending;
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            do
            {
                _again = false;
                await Task.Delay(debounce, token);
                token.ThrowIfCancellationRequested();
                _running = true;
                try { await check(token); }
                finally { _running = false; }
            }
            while (_again && !token.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    // Calls return true only for transient failures. Each platform exhausts its own finite budget.
    internal static async Task RetryTransientAsync(Func<Task<bool>> check, CancellationToken ct,
        params TimeSpan[] delays)
    {
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (!await check() || attempt >= delays.Length) return;
            await Task.Delay(delays[attempt], ct);
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
