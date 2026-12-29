namespace CloudLitePlayer.Services;

internal static class SessionRetry
{
    // 仅临时失败才重试。两次补查之间按平台独立等待，关掉保持登录时立即取消。
    internal static async Task RunAsync(Func<Task<bool>> retryNeeded, CancellationToken ct,
        params TimeSpan[] delays)
    {
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (!await retryNeeded() || attempt == delays.Length) return;
            await Task.Delay(delays[attempt], ct);
        }
    }
}
