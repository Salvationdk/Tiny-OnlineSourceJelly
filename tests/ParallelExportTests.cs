using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

internal static class ParallelExportTests
{
    internal static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "tiny-parallel-writer-" + Guid.NewGuid());
        var source = new SourceEntry { Id = "parallel-test", Name = "DR test" };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var concurrent = Path.Combine(root, "concurrent");
            var channel = Channel.CreateUnbounded<MediaItemInfo>();
            using var assets = new BlockedAssets();
            using var http = new HttpClient(assets);
            var events = new ConcurrentQueue<(int Slot, string Title, string Activity)>();
            var run = LibraryExporter.SyncSourceAsync(concurrent, "", source, [], true, false, true, http,
                limit.Token, incoming: channel.Reader, exportWorkerCount: 2,
                onExportWorker: (slot, title, activity) => events.Enqueue((slot, title, activity)));
            channel.Writer.TryWrite(Movie("1", withCover: true));
            channel.Writer.TryWrite(Movie("2", withCover: true));
            channel.Writer.TryWrite(Movie("3", withCover: true));
            await assets.TwoActive.Task.WaitAsync(limit.Token);
            Check(Streams(concurrent).Length == 2 && !run.IsCompleted, "Export did not run in parallel before channel completion.");
            Check(events.Where(e => e.Activity == "Henter coverbillede").Select(e => e.Slot).Distinct().Count() == 2, "Both real export slots were not visible.");
            assets.Release.TrySetResult();
            channel.Writer.TryComplete();
            var completed = await run.WaitAsync(limit.Token);
            Check(completed.ValidCount == 3 && completed.AddedCount == 3 && assets.Peak == 2, "Pool limit or progress incorrect.");
            Check(events.GroupBy(e => e.Slot).All(g => g.Last().Activity.Length == 0), "Export activity never cleared.");

            var episodes = Path.Combine(root, "series");
            using var seriesAssets = new CountingAssets();
            using var seriesHttp = new HttpClient(seriesAssets);
            await LibraryExporter.SyncSourceAsync(episodes, "", source, [Episode("1"), Episode("2")], true, false, true,
                seriesHttp, limit.Token, exportWorkerCount: 2);
            Check(Streams(episodes).Length == 2 && seriesAssets.Count == 1, "Shared series cover was duplicated or an episode lost.");
            Check(Directory.GetFiles(episodes, "tvshow.nfo", SearchOption.AllDirectories).Length == 1 &&
                  Directory.GetFiles(episodes, "season.nfo", SearchOption.AllDirectories).Length == 1, "Series/season NFO missing or duplicated.");

            // Simulate v37 registry entries without series identity. A matching
            // existing NFO identifies the tree; an unreadable one protects its assets.
            var registryPath = Directory.GetFiles(episodes, "parallel-test.json", SearchOption.AllDirectories).Single();
            void ResetLegacyRegistry()
            {
                var old = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(registryPath))!.AsObject();
                foreach (var (_, entry) in old) entry!.AsObject().Remove("SeriesIdentity");
                File.WriteAllText(registryPath, old.ToJsonString());
            }
            ResetLegacyRegistry();
            await LibraryExporter.SyncSourceAsync(episodes, "", source, [Episode("3")], true, false, true,
                seriesHttp, limit.Token, exportWorkerCount: 2);
            Check(Streams(episodes).Length == 3 && seriesAssets.Count == 2, "Matching legacy series did not migrate.");
            ResetLegacyRegistry();
            var legacyNfo = Directory.GetFiles(episodes, "tvshow.nfo", SearchOption.AllDirectories).Single();
            File.WriteAllText(legacyNfo, "Preserve unknown legacy data");
            await LibraryExporter.SyncSourceAsync(episodes, "", source, [Episode("4")], true, false, true,
                seriesHttp, limit.Token, exportWorkerCount: 2);
            Check(Streams(episodes).Length == 4 && seriesAssets.Count == 2 &&
                  File.ReadAllText(legacyNfo) == "Preserve unknown legacy data", "Unknown legacy series assets were modified.");

            var colliding = Path.Combine(root, "collision");
            var longId = new string('1', 48);
            var first = Movie(longId + "2");
            var alias = Movie(longId + "3");
            first.Title = alias.Title = "Identisk titel";
            try
            {
                await LibraryExporter.SyncSourceAsync(colliding, "", source, [first, alias], true, false, true,
                    seriesHttp, limit.Token, exportWorkerCount: 2);
                throw new InvalidOperationException("Sanitized path collision not rejected.");
            }
            catch (IOException ex) when (ex.Message.Contains("samme eksportsti", StringComparison.Ordinal)) { }
            Check(Streams(colliding).Length == 1 && File.ReadAllText(Streams(colliding).Single()) == first.DirectStreamUrl,
                "Colliding item overwrote the first export.");
            Check(RegistryCount(colliding) == 1, "Unexpected worker failure did not retain completed registry entries.");

            var stopped = Path.Combine(root, "stop");
            var pending = Channel.CreateUnbounded<MediaItemInfo>();
            await using var control = new SyncRunControl();
            using var stopToken = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, control.Token);
            using var stopAssets = new BlockedAssets();
            using var stopHttp = new HttpClient(stopAssets);
            var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopRun = LibraryExporter.SyncSourceAsync(stopped, "", source, [], true, false, true, stopHttp,
                stopToken.Token, incoming: pending.Reader, control: control, exportWorkerCount: 2,
                onProgress: (done, _, _, _, _) => { if (done == 1) registered.TrySetResult(); });
            Check(control.Pause() && control.Status.IsPaused, "Waiting on the queue blocked pause.");
            pending.Writer.TryWrite(Movie("4"));
            Check(control.Resume(), "Could not resume a queue wait.");
            await registered.Task.WaitAsync(limit.Token);
            pending.Writer.TryWrite(Movie("5", withCover: true));
            await stopAssets.OneActive.Task.WaitAsync(limit.Token);
            Check(control.Stop(), "Stop was not possible during export.");
            try
            {
                await stopRun.WaitAsync(limit.Token);
                throw new InvalidOperationException("Stopped export unexpectedly finished.");
            }
            catch (OperationCanceledException) when (control.Token.IsCancellationRequested) { }
            Check(RegistryCount(stopped) == 1 && Streams(stopped).Any(p => p.Contains("[4]", StringComparison.Ordinal)),
                "Stopped export did not preserve the completed item in its registry.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static MediaItemInfo Movie(string id, bool withCover = false) => new()
    {
        Provider = "drtv", ItemId = id, Title = "Film " + id, DirectStreamUrl = "https://media.dr.dk/" + id + ".m3u8",
        UseRedirectEndpoint = false, CoverUrl = withCover ? "https://media.dr.dk/" + id + ".jpg" : "",
    };

    private static MediaItemInfo Episode(string id) => new()
    {
        Provider = "drtv", ItemId = id, Title = "Afsnit " + id, SeriesId = "Series One", SeriesTitle = "Series One",
        SeasonNumber = 1, EpisodeNumber = int.Parse(id), Kind = MediaItemKind.Episode,
        DirectStreamUrl = "https://media.dr.dk/" + id + ".m3u8", UseRedirectEndpoint = false,
        SeriesCoverUrl = "https://media.dr.dk/series.jpg",
    };

    private static string[] Streams(string root) => Directory.GetFiles(root, "*.strm", SearchOption.AllDirectories);
    private static int RegistryCount(string root)
    {
        using var registry = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(root, "parallel-test.json", SearchOption.AllDirectories).Single()));
        return registry.RootElement.EnumerateObject().Count();
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private sealed class CountingAssets : HttpMessageHandler
    {
        internal int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Count);
            return Task.FromResult(Image());
        }
    }

    private sealed class BlockedAssets : HttpMessageHandler
    {
        internal readonly TaskCompletionSource OneActive = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource TwoActive = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Peak;
        private int running;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var active = Interlocked.Increment(ref running);
            lock (this) Peak = Math.Max(Peak, active);
            OneActive.TrySetResult();
            if (active == 2) TwoActive.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(token);
                return Image();
            }
            finally { Interlocked.Decrement(ref running); }
        }
    }

    private static HttpResponseMessage Image() => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
}
