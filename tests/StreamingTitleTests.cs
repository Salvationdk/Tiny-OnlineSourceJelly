using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Jellyfin.Plugin.TinyOnlineSourceJelly;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;

internal static class StreamingTitleTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    internal static async Task RunAsync()
    {
        var config = Plugin.Instance.Configuration;
        var mode = config.WorkerMode;
        var count = config.WorkerCount;
        var batch = config.PartialSyncBatchSize;
        try
        {
            config.WorkerMode = "manual";
            config.WorkerCount = 2;
            config.PartialSyncBatchSize = 0;
            await FastTitleDoesNotWaitAsync();
            await ActiveChecksRespectLongestRetryAfterAsync();
            await AuthFailureStopsNewWorkAsync();
        }
        finally
        {
            config.WorkerMode = mode;
            config.WorkerCount = count;
            config.PartialSyncBatchSize = batch;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static async Task FastTitleDoesNotWaitAsync()
    {
        var handler = new MockCatalog();
        using var http = new HttpClient(handler);
        using var timeout = new CancellationTokenSource(Deadline);
        var ready = new ConcurrentQueue<string>();
        var progressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = new DrtvAdapter().ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/liste/pipe-test" },
            http, null, timeout.Token, item =>
            {
                ready.Enqueue(item.ItemId);
                if (item.ItemId == "303") progressed.TrySetResult();
            });
        try
        {
            await handler.SlowStarted.Task.WaitAsync(Deadline);
            await progressed.Task.WaitAsync(Deadline);
            Check(ready.SequenceEqual(new[]{"302","303"}) && !scan.IsCompleted,
                "A fast title must enter export immediately and its freed slot must take the next title while the first is blocked");
            Check(handler.Peak == 2, "Title lookups exceed the worker limit or do not overlap");
        }
        finally
        {
            handler.ReleaseSlow.TrySetResult();
            await scan.WaitAsync(Deadline);
        }
        Check(scan.Result.CatalogValid == 3 && ready.SequenceEqual(new[]{"302","303","301"}),
            "The completed checkpoint must include all three unique titles");
    }

    private static async Task ActiveChecksRespectLongestRetryAfterAsync()
    {
        var handler = new MockCatalog(throttle: true);
        using var http = new HttpClient(handler);
        using var timeout = new CancellationTokenSource(Deadline);
        var rateReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new ConcurrentQueue<string>();
        var scan = new DrtvAdapter().ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/liste/pipe-test" },
            http, progress =>
            {
                if (progress.LatestError?.Contains("429") == true) rateReported.TrySetResult();
            }, timeout.Token, item => ready.Enqueue(item.ItemId));
        try
        {
            await handler.SlowStarted.Task.WaitAsync(Deadline);
            await rateReported.Task.WaitAsync(Deadline);
            Check(!scan.IsCompleted && handler.LookedUp.ToHashSet().SetEquals(new[]{"301","302"}),
                "The throttle report must stop new admissions, even while already-admitted checks drain");
        }
        finally
        {
            handler.ReleaseSlow.TrySetResult();
            await scan.WaitAsync(Deadline);
        }

        Check(scan.Result.IsPartial && scan.Result.RecommendedRetryDelay == TimeSpan.FromSeconds(120) &&
            scan.Result.ProcessedIds.Count == 0 && ready.IsEmpty &&
            handler.LookedUp.ToHashSet().SetEquals(new[]{"301","302"}),
            "A throttle must honor the longest active Retry-After without treating pending items as processed");
    }

    private static async Task AuthFailureStopsNewWorkAsync()
    {
        var handler = new MockCatalog(requireLogin: true);
        using var http = new HttpClient(handler);
        using var timeout = new CancellationTokenSource(Deadline);
        var authReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new ConcurrentQueue<string>();
        var scan = new DrtvAdapter().ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/liste/pipe-test" },
            http, progress =>
            {
                if (progress.Phase == "Login-fejl") authReported.TrySetResult();
            }, timeout.Token, item => ready.Enqueue(item.ItemId));
        try
        {
            await handler.SlowStarted.Task.WaitAsync(Deadline);
            await authReported.Task.WaitAsync(Deadline);
            Check(!scan.IsCompleted && handler.LookedUp.ToHashSet().SetEquals(new[]{"301","302"}),
                "An authorization failure must stop new admissions before earlier work finishes");
        }
        finally
        {
            handler.ReleaseSlow.TrySetResult();
            await scan.WaitAsync(Deadline);
        }
        Check(scan.Result.AbortExport && !scan.Result.IsPartial && scan.Result.ProcessedIds.Count == 0 &&
            scan.Result.CatalogFailed == 1 && ready.IsEmpty,
            "An authorization failure must not publish the later result or authorize cleanup");
    }

    private sealed class MockCatalog(bool throttle = false, bool requireLogin = false) : HttpMessageHandler
    {
        private int active;
        private int peak;
        internal readonly TaskCompletionSource SlowStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseSlow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<string> LookedUp = new();
        internal int Peak => Volatile.Read(ref peak);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            var uri = req.RequestUri!;
            var path = uri.AbsolutePath;
            if (path.EndsWith("/page"))
            {
                return Json(Uri.UnescapeDataString(uri.Query).Contains("path=/liste/pipe-test&", StringComparison.Ordinal)
                    ? """{"items":[{"id":"301","type":"movie"},{"id":"302","type":"movie"},{"id":"303","type":"movie"}]}"""
                    : """{"items":[{"id":"304","type":"movie"}]}""");
            }
            if (requireLogin && path.EndsWith("/302/videos"))
                return new(HttpStatusCode.Unauthorized);
            if (path.EndsWith("/videos"))
                return Json("""[{"url":"https://media.dr.dk/test.m3u8","format":"hls","drm":false}]""");
            var id = uri.Segments[^1];
            LookedUp.Enqueue(id);
            var activeNow = Interlocked.Increment(ref active);
            while (true)
            {
                var old = Peak;
                if (old >= activeNow || Interlocked.CompareExchange(ref peak, activeNow, old) == old) break;
            }
            try
            {
                if (id == "301")
                {
                    SlowStarted.TrySetResult();
                    await ReleaseSlow.Task.WaitAsync(token);
                }
                else if (id == "302")
                {
                    // Establish two overlapping admissions deterministically.
                    await SlowStarted.Task.WaitAsync(token);
                }
                if (throttle)
                {
                    var rate = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    rate.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(id == "301" ? 120 : 30));
                    return rate;
                }
                return Json("""{"type":"movie","title":"Testfilm"}""");
            }
            finally { Interlocked.Decrement(ref active); }
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
