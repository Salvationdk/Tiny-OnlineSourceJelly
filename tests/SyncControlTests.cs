using System.Net;
using System.Text;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

internal static class SyncControlTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    internal static async Task RunAsync()
    {
        await GateAsync();
        await AdapterAsync();
        await ExporterAsync();
        await CoordinatorAsync();
    }

    private static async Task GateAsync()
    {
        await using var control = new SyncRunControl();
        var first = await control.EnterAsync(control.Token);
        Check(control.Pause() && control.Status is (true, false, false), "Pause must wait for active I/O");
        var waiting = control.EnterAsync(control.Token).AsTask();
        Check(!waiting.IsCompleted, "Paused gate admitted a new unit");
        first.Dispose();
        Check(control.Status is (true, true, false), "Pause must settle only after active unit leaves");
        Check(control.Resume(), "Could not resume");
        using (await waiting.WaitAsync(Deadline))
            Check(control.Status is (false, false, false), "Resumed gate state");
        Check(control.Pause(), "Could not pause again");
        var halted = control.EnterAsync(control.Token).AsTask();
        Check(control.Stop() && !control.Resume(), "Stop must supersede pause");
        try { using var unexpected = await halted.WaitAsync(Deadline); throw new Exception("Stop did not wake paused work"); }
        catch (OperationCanceledException) { }
        await using var download = new SyncRunControl(supportsPause: false);
        Check(!download.Pause() && download.Stop(), "FFmpeg task may stop but cannot pause");
    }

    private static async Task AdapterAsync()
    {
        await using var control = new SyncRunControl();
        var handler = new MockCatalog();
        using var http = new HttpClient(handler);
        var adapter = new DrtvAdapter();
        // Direct item URL under this category produces two metadata lookups; the
        // synthetic handler blocks the first catalog response, not real DR.
        var task = adapter.ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/liste/pause-check" }, http, null, control.Token, control: control);
        await handler.Entered.Task.WaitAsync(Deadline);
        Check(control.Pause() && !control.Status.IsPaused, "Catalog pause incorrectly reported before HTTP drained");
        handler.Continue.TrySetResult();
        await WaitUntilAsync(() => control.Status.IsPaused);
        Check(handler.ItemCalls == 0 && !task.IsCompleted, "New DRTV work started while paused");
        Check(control.Resume(), "Adapter did not resume");
        var result = await task.WaitAsync(Deadline);
        Check(result.CatalogValid == 2 && handler.ItemCalls == 2, "Resumed adapter did not validate both titles");
    }

    private static async Task ExporterAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "tiny-stop-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var control = new SyncRunControl();
            var source = new SourceEntry { Name = "DR" };
            using var http = new HttpClient(new MockCatalog());
            MediaItemInfo Item(string id) => new() { Provider = "drtv", ItemId = id, Title = "Film " + id, DirectStreamUrl = "https://media.dr.dk/test.m3u8", UseRedirectEndpoint = false };
            await LibraryExporter.SyncSourceAsync(path, "", source, new(){Item("90")}, true, false, true, http, default);
            var events = LibraryExporter.SyncSourceAsync(path, "", source, new(){Item("91"), Item("92")}, true, true, false, http, control.Token,
                onProgress: (done, _, _, _, _) => { if (done == 1) control.Pause(); }, control: control);
            await WaitUntilAsync(() => control.Status.IsPaused);
            Check(!events.IsCompleted && Directory.GetFiles(path, "*.strm", SearchOption.AllDirectories).Length == 2, "Pause must not export second item or prune prior titles");
            Check(control.Stop(), "Could not stop paused exporter");
            try { await events.WaitAsync(Deadline); throw new Exception("Stop did not cancel exporter"); }
            catch (OperationCanceledException) { }
            var completed = Directory.GetFiles(path, "*.strm", SearchOption.AllDirectories);
            Check(completed.Length == 2 && completed.Any(x => x.Contains("[90]")) && completed.Any(x => x.Contains("[91]")), "Cancel must preserve prior titles and completed writes");
            // If cancellation lost item 91's registration, this verified follow-up
            // could not prune it. The state should contain both completed entries.
            var pruned = await LibraryExporter.SyncSourceAsync(path, "", source, new(){Item("90")}, true, true, false, http, default);
            Check(pruned.RemovedCount == 1 && Directory.GetFiles(path, "*.strm", SearchOption.AllDirectories).Length == 1, "Stopped run lost completed file registration");
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    private static async Task CoordinatorAsync()
    {
        // Set up a real pending retry without any private account or live DR
        // access. Call the real control endpoint's service seam throughout.
        const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var type = typeof(SyncService);
        var runLock = type.GetField("RunLock", Hidden)!.GetValue(null)!;
        var reserve = type.GetMethod("ReserveLocked", Hidden)!;
        var schedule = type.GetMethod("SchedulePartialSync", Hidden)!;
        var release = type.GetMethod("ReleaseRunAsync", Hidden)!;
        var config = Jellyfin.Plugin.TinyOnlineSourceJelly.Plugin.Instance.Configuration;
        var source = new SourceEntry { NextPartialSyncUtc = "2000-01-01 00:01:00 UTC" };
        config.Sources.Add(source);
        SyncRunControl control;
        DateTime pendingDue;
        lock (runLock)
        {
            control = (SyncRunControl)reserve.Invoke(null, new object[] { true, true })!;
            Check((bool)schedule.Invoke(null, new object?[] { null, TimeSpan.FromSeconds(1), null, control })!, "Could not schedule real retry");
            Check(!SyncService.StartSyncInBackground(null, null, null).Started, "A reserved job must prevent a parallel start");
            Check(SyncService.ControlSync("pause").Success, "Could not pause during retry hand-off");
            Check(SyncService.GetProgress() is { IsPaused: true, CanResume: true, CanStop: true }, "Wrong late-pause state");
            pendingDue = DateTime.UtcNow.AddSeconds(1.2);
        }
        try
        {
            await (Task)release.Invoke(null, new object[] { control })!;
            Check(SyncService.GetProgress() is { IsPaused: true, CanResume: true, CanStop: true, PartialSyncScheduled: true }, "Late pause lost during hand-off");
            Check(!SyncService.StartSyncInBackground(null, null, null).Started, "Paused retry must not be silently replaced");
            lock (runLock)
            {
                Check(SyncService.ControlSync("resume").Success, "Could not resume a pending retry");
                Check(SyncService.GetProgress() is { IsPaused: false, CanPause: true, CanStop: true }, "Wrong resumed waiting state");
                Check(SyncService.ControlSync("stop").Success, "Could not stop resumed retry");
            }
            var settling = pendingDue - DateTime.UtcNow;
            if (settling > TimeSpan.Zero) await Task.Delay(settling);
            Check(SyncService.GetProgress() is { IsStopped: true, IsRunning: false, CanStop: false, PartialSyncScheduled: false, Phase: "Stoppet" }
                && source.NextPartialSyncUtc.Length == 0, "A stopped timer restarted the run or left a phantom time");
            Check(!SyncService.ControlSync("resume").Success, "A canceled timer must not be resumable");
            using var caller = new CancellationTokenSource();
            caller.Cancel();
            try { await SyncService.RunSyncAsync(null, null, null, caller.Token); throw new Exception("Jellyfin cancellation was swallowed"); }
            catch (OperationCanceledException) { }
        }
        finally { config.Sources.Remove(source); }
    }

    private static async Task WaitUntilAsync(Func<bool> done)
    {
        using var cts = new CancellationTokenSource(Deadline);
        while (!done()) await Task.Delay(1, cts.Token);
    }

    private sealed class MockCatalog : HttpMessageHandler
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ItemCalls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            var uri = req.RequestUri!;
            var query = Uri.UnescapeDataString(uri.Query);
            string json;
            if (query.Contains("path=/liste/pause-check&"))
            {
                Entered.TrySetResult();
                await Continue.Task.WaitAsync(token);
                json = """{"items":[{"id":"91","type":"movie"},{"id":"92","type":"movie"}]}""";
            }
            else if (uri.AbsolutePath.EndsWith("/page"))
                json = """{"items":[{"id":"93","type":"movie"}]}""";
            else if (uri.AbsolutePath.EndsWith("/videos"))
                json = """[{"url":"https://media.dr.dk/file.m3u8","format":"hls","drm":false}]""";
            else
            {
                Interlocked.Increment(ref ItemCalls);
                json = """{"id":"91","type":"movie","title":"Eksempel"}""";
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
