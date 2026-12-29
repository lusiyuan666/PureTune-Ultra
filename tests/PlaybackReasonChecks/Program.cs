using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using Failure = CloudLitePlayer.Services.NeteaseApiClient.SongUrlFailureReason;

// No session file, real network or audio device.
var empty = new { id = 7, code = 200, url = (string?)null };
var trial = new { id = 7, code = 200, freeTrialInfo = new { start = 15, end = 45 } };
await Check("空地址后服务异常", call => call == 1 ? empty : throw new HttpRequestException(null, null, HttpStatusCode.ServiceUnavailable),
    Failure.NetworkOrPolicyError);
await Check("只有 404", _ => throw new HttpRequestException(null, null, HttpStatusCode.NotFound),
    Failure.CopyrightOrUnavailable);
await Check("连接中断", _ => throw new HttpRequestException(), Failure.NetworkOrPolicyError);
await Check("只有空地址", _ => empty, Failure.CopyrightOrUnavailable);
await Check("单曲服务异常", _ => new { id = 7, code = 503 }, Failure.NetworkOrPolicyError);
await Check("限流优先", _ => new { id = 7, code = 429, trial.freeTrialInfo }, Failure.RateLimitedOrRisk);
await Check("平台限流", _ => new { id = 7, code = 429 }, Failure.RateLimitedOrRisk);
await Check("试听", _ => trial, Failure.VipRequired, 30);
await Check("损坏的时段", _ => new { id = 7, freeTrialInfo = new { start = 15, end = 0 } },
    Failure.VipRequired);

static async Task Check(string name, Func<int, object> answer, Failure expected, int? seconds = null)
{
    using var handler = new Reply(answer);
    using var api = new NeteaseApiClient(handler);
    var result = await api.GetSongUrlDetailedAsync(7, AudioQuality.Standard);
    if (result.PreviewSeconds != seconds || result.FailureReason != expected || result.Url != null ||
        (expected is Failure.VipRequired or Failure.RateLimitedOrRisk && handler.Count != 1))
        throw new InvalidOperationException($"{name}: {result.FailureReason}, {handler.Count} calls");
    Console.WriteLine($"通过 {name}");
}

sealed class Reply(Func<int, object> answer) : HttpMessageHandler
{
    public int Count { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var json = JsonSerializer.Serialize(new { code = 200, data = new[] { answer(++Count) } });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
    }
}
