using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace MacroPilot.Cloud;

public sealed record CloudBatchFailure(string Name, string Message);
public sealed class CloudBatchResult<T>
{
    public List<T> Completed { get; } = new();
    public List<CloudBatchFailure> Failed { get; } = new();
    public int Total { get; internal set; }
    public int Pending => Total - Completed.Count - Failed.Count;
    public bool Cancelled { get; internal set; }
    public string Summary => $"成功 {Completed.Count}/{Total}，失败 {Failed.Count}，未完成 {Pending}" + (Cancelled ? "（已取消）" : "");
}

/// <summary>Bounded sequential transfers. Preserve acknowledged successes on failure/cancellation.</summary>
public static class CloudBatch
{
    public static async Task<CloudBatchResult<TResult>> Run<T, TResult>(IReadOnlyList<T> items, Func<T, string> name,
        Func<T, CancellationToken, Task<TResult>> transfer, CancellationToken ct, Action<int, string>? progress = null,
        Func<CancellationToken, Task>? rateLimitWait = null)
    {
        var result = new CloudBatchResult<TResult> { Total = items.Count };
        for (int i = 0; i < items.Count; i++)
        {
            if (ct.IsCancellationRequested) { result.Cancelled = true; break; }
            string label = name(items[i]);
            progress?.Invoke(i + 1, label);
            try
            {
                TResult value;
                try { value = await transfer(items[i], ct); }
                catch (CloudApiException ex) when (ex.Status == HttpStatusCode.TooManyRequests)
                {
                    // The plan API's per-user window is 60s. Retry a rejected request once,
                    // keeping cancellation responsive; do not automatically retry uncertain writes.
                    progress?.Invoke(i + 1, "请求限流，等待后重试：" + label);
                    await (rateLimitWait?.Invoke(ct) ?? Task.Delay(TimeSpan.FromSeconds(60), ct));
                    ct.ThrowIfCancellationRequested();
                    value = await transfer(items[i], ct);
                }
                result.Completed.Add(value);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { result.Cancelled = true; break; }
            catch (Exception ex)
            {
                result.Failed.Add(new(label, ex is OperationCanceledException ? "请求超时，请刷新后确认云端结果。" : ex.Message));
                if (ex is HttpRequestException or OperationCanceledException ||
                    ex is CloudApiException api && api.Status is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestEntityTooLarge)
                    break;
            }
        }
        return result;
    }
}
