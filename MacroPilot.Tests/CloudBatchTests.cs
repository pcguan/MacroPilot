using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MacroPilot.Cloud;
using Xunit;

namespace MacroPilot.Tests;

public sealed class CloudBatchTests
{
    [Fact]
    public async Task SelectedSubsetOnlyTransfersSelectedItems()
    {
        var all = Enumerable.Range(0, 10).ToList(); var selected = new[] { all[2], all[7] };
        var result = await CloudBatch.Run(selected, n => n.ToString(), (n, _) => Task.FromResult(n), default);
        Assert.Equal(selected, result.Completed); Assert.Equal(0, result.Pending);
    }
    [Fact]
    public async Task FullBatchTransfersEveryItemSequentially()
    {
        int active = 0;
        var all = Enumerable.Range(0, 100).ToArray();
        var result = await CloudBatch.Run(all, n => n.ToString(), async (n, _) =>
        {
            Assert.Equal(1, Interlocked.Increment(ref active)); await Task.Yield();
            Interlocked.Decrement(ref active); return n;
        }, default);
        Assert.Equal(all, result.Completed); Assert.Empty(result.Failed);
    }
    [Fact]
    public async Task IndividualFailurePreservesSuccessAndContinues()
    {
        var result = await CloudBatch.Run(new[] { 1, 2, 3 }, n => n.ToString(), (n, _) => n == 2
            ? Task.FromException<int>(new InvalidOperationException("bad image")) : Task.FromResult(n), default);
        Assert.Equal(new[] { 1, 3 }, result.Completed); Assert.Equal("2", Assert.Single(result.Failed).Name); Assert.Equal(0, result.Pending);
    }
    [Fact]
    public async Task CancellationPreservesCompletedDownloadsAndStopsRemaining()
    {
        using var cancel = new CancellationTokenSource();
        var result = await CloudBatch.Run(new[] { 1, 2, 3 }, n => n.ToString(), (n, ct) =>
        { if (n == 2) { cancel.Cancel(); ct.ThrowIfCancellationRequested(); } return Task.FromResult(n); }, cancel.Token);
        Assert.Equal(new[] { 1 }, result.Completed); Assert.True(result.Cancelled); Assert.Equal(2, result.Pending); Assert.Empty(result.Failed);
    }
    [Fact]
    public async Task LogoutDuringBatchStopsAfterUnauthorizedResponse()
    {
        var result = await CloudBatch.Run(new[] { 1, 2, 3 }, n => n.ToString(), (n, _) => n == 2
            ? Task.FromException<int>(new CloudApiException(HttpStatusCode.Unauthorized, "expired")) : Task.FromResult(n), default);
        Assert.Equal(new[] { 1 }, result.Completed); Assert.Single(result.Failed); Assert.Equal(1, result.Pending);
    }
    [Fact]
    public async Task RateLimitRetriesRejectedRequestOnceWithoutDuplicatingSuccesses()
    {
        int attempts = 0, waits = 0;
        var result = await CloudBatch.Run(new[] { 1, 2 }, n => n.ToString(), (n, _) =>
        {
            attempts++;
            return attempts == 2 ? Task.FromException<int>(new CloudApiException(HttpStatusCode.TooManyRequests, "wait")) : Task.FromResult(n);
        }, default, rateLimitWait: _ => { waits++; return Task.CompletedTask; });
        Assert.Equal(new[] { 1, 2 }, result.Completed); Assert.Equal(3, attempts); Assert.Equal(1, waits);
    }
}
