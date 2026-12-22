using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.TinyOnlineSourceJelly;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
// The Jellyfin page loader may interpret JavaScript interpolation as localization.
var configPage = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "configPage.html"));
Assert(!configPage.Contains("$" + "{", StringComparison.Ordinal), "Avoid localization tokens inside the plugin page");
foreach (var provider in new[] { "auto", "drtv" })
{
    Assert(new SourceEntry { Provider = provider, Url = "https://www.dr.dk/drtv" }.IsSupported(), "DR allowed");
    Assert(!new SourceEntry { Provider = provider, Url = "https://example.org/" }.IsSupported(), "External source blocked");
}
foreach (var url in new[] { "https://dr.dk.example/", "http://dr.dk/", "https://x@dr.dk/", "https://dr.dk:444/" })
    Assert(!new SourceEntry { Provider = "drtv", Url = url }.IsSupported(), "Reject unsafe DR source URL");
Assert(!new SourceEntry { Provider = "legacy", Url = "https://www.dr.dk/drtv" }.IsSupported(), "Legacy provider blocked");
Assert(!configPage.Contains("tsj123") && !configPage.Contains("tsjStreamSetup") &&
    !configPage.Contains("tsjFm") && !configPage.Contains("tsjHdf"), "Removed external source controls");
var logSource = new SourceEntry();
logSource.AddFailureDetails(Enumerable.Range(1, 1200).Select(n => "Fejl " + n));
logSource.AddFailureDetails(new[] { "Fejl 1", "Anden batch" });
Assert(logSource.InvalidDetails.Count == 1201 && logSource.InvalidDetails[1200] == "Anden batch", "Complete failure log across batches");
var workerConfig = new PluginConfiguration { WorkerMode = "auto", WorkerCount = 8 };
Assert(workerConfig.EffectiveWorkerCount(1) == 1 && workerConfig.EffectiveWorkerCount(4) == 2 &&
    workerConfig.EffectiveWorkerCount(64) == 8, "Conservative bounded auto worker count");
workerConfig.WorkerMode = "manual";
Assert(workerConfig.EffectiveWorkerCount(2) == 8, "Explicit manual worker choice on slower CPU");
workerConfig.WorkerCount = 500;
Assert(workerConfig.EffectiveWorkerCount() == 16, "Bounded worker limit");
workerConfig.ExportWorkerMode = "auto";
Assert(workerConfig.EffectiveExportWorkerCount(1) == 1 && workerConfig.EffectiveExportWorkerCount(8) == 2 &&
    workerConfig.EffectiveExportWorkerCount(64) == 4, "Conservative bounded auto export count");
workerConfig.ExportWorkerMode = "manual";
workerConfig.ExportWorkerCount = 4;
Assert(workerConfig.EffectiveExportWorkerCount(2) == 4, "Independent export worker choice");
workerConfig.ExportWorkerCount = 500;
Assert(workerConfig.EffectiveExportWorkerCount() == 8 && workerConfig.EffectiveWorkerCount() == 16, "Independent bounded pool limits");
var migration = new SourceEntry { Url = "https://www.dr.dk/drtv", InvalidCount = 1137,
    LastError = "Kataloget kunne ikke verificeres fuldstændigt. Eksisterende titler bevaret. Forældet DR-liste (HTTP 404: Unknown list), side 1. Oprydning er udsat.",
    InvalidDetails = Enumerable.Range(1,1137).Select(n => $"Titel ({n}): Ingen brugbar HLS · DRM-beskyttet HLS · 404/410 på nogle kvaliteter").ToList() };
Assert(migration.ReclassifyLegacyDrmReport() && migration.InvalidCount == 0 &&
    migration.DrmCount == 1137 && migration.SkipDetails.Count == 1137 && migration.LastError == "" &&
    migration.CatalogWarning.Contains("Unknown list") && !migration.ReclassifyLegacyDrmReport(), "Exact v35 DRM report migration, idempotent");
var mixedLegacy = new SourceEntry { Url="https://www.dr.dk/drtv", InvalidCount=1, InvalidDetails=new(){"Andre fejl"} };
Assert(!mixedLegacy.ReclassifyLegacyDrmReport() && mixedLegacy.InvalidCount==1, "Do not reclassify ambiguous failures");
await WriterTelemetryTests.RunAsync();
await AtomicWriteTests.RunAsync();
await SyncControlTests.RunAsync();
await StreamingTitleTests.RunAsync();
await ParallelExportTests.RunAsync();
var root = Path.Combine(Path.GetTempPath(), "tiny-tests-" + Guid.NewGuid());
Directory.CreateDirectory(root);
try
{
    var config = Plugin.Instance.Configuration;
    config.PartialSyncBatchSize = 20;
    config.OutputDirectory = root;
    var source = new SourceEntry { Name = "DR", Url = "https://www.dr.dk/drtv" };
    var fake = new MockDr();
    using var http = new HttpClient(fake);
    var adapter = new DrtvAdapter();
    MediaItemInfo Item(string id) => new()
    {
        Provider = "drtv", ItemId = id, Title = "Film " + id,
        DirectStreamUrl = "https://media.dr.dk/test.m3u8", UseRedirectEndpoint = false,
    };
    Task<ExportSummary> Export(List<MediaItemInfo> list, bool partial, IEnumerable<string>? keys = null, IEnumerable<string>? protection = null, Action<int,int,string,int,int>? progress = null) =>
        LibraryExporter.SyncSourceAsync(root, "", source, list, true, true, partial, http, default, keys, protection, progress);

    await Export(new() { Item("999"), Item("44"), Item("45") }, false);
    var stale = Directory.GetFiles(root, "*.strm", SearchOption.AllDirectories).Single(x => x.Contains("[999]"));
    File.WriteAllText(Path.Combine(Path.GetDirectoryName(stale)!, "manual.mp4"), "keep");
    var uncertain = Directory.GetFiles(root, "*.strm", SearchOption.AllDirectories).Single(x => x.Contains("[44]"));
    var expired = Directory.GetFiles(root, "*.strm", SearchOption.AllDirectories).Single(x => x.Contains("[45]"));
    var workerEvents = new System.Collections.Concurrent.ConcurrentQueue<(int Slot,string Activity)>();
    var category = await adapter.ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/kategorier/f" }, http, null, default,
        onWorker: (slot,activity) => workerEvents.Enqueue((slot,activity)));
    Assert(workerEvents.Count(e => e.Activity.StartsWith("Metadata · henter programdata")) == 3 &&
        workerEvents.Count(e => e.Activity.StartsWith("Metadata · finder billedreferencer")) == 3 &&
        workerEvents.Count(e => e.Activity.StartsWith("Stream")) == 3 &&
        workerEvents.Select(e => e.Slot).Distinct().Count() == 2 &&
        workerEvents.GroupBy(e => e.Slot).All(g => g.Last().Activity.Length == 0), "Live worker status did not reset");
    Assert(category.ValidItems.Select(x => x.ItemId).OrderBy(x => x).SequenceEqual(new[] { "81", "82", "83" }), "Category discovery failed");
    Assert(category.ValidItems.Single(x => x.ItemId == "81").Metadata.Fields["genre"].Single() == "Sport", "Catalog genre fallback");
    Assert(fake.Peak == 2, "Expected two concurrent workers");
    Assert(category.ValidItems.Single(x => x.ItemId == "81").IsNews == true, "Missing news membership");
    Assert(category.ValidItems.Single(x => x.ItemId == "82").IsNews == false, "Unrelated movie marked as news");
    var removalRoot = Path.Combine(root, "explicit-removal");
    await LibraryExporter.SyncSourceAsync(removalRoot, "", source, new(){Item("44"), Item("45"), Item("999")}, true, false, true, http, default);
    await LibraryExporter.SyncSourceAsync(removalRoot, "", source, new(), true, true, true, http, default,
        protectedKeys: new[]{"drtv:44"}, confirmedUnavailableKeys: new[]{"drtv:44","drtv:45"});
    var remaining = Directory.GetFiles(removalRoot, "*.strm", SearchOption.AllDirectories);
    Assert(remaining.Length == 2 && remaining.Any(f => f.Contains("[44]")) && remaining.Any(f => f.Contains("[999]")),
        "Incomplete inventory: only confirmed unavailable entries removed, protected and unseen retained");
    Directory.Delete(removalRoot, true);
    var pipelineRoot = Path.Combine(root, "overlap");
    var files = System.Threading.Channels.Channel.CreateUnbounded<MediaItemInfo>();
    var writer = LibraryExporter.SyncSourceAsync(pipelineRoot, "", source, new(), true, false, true, http, default,
        onProgress: (done, _, _, _, _) => { if (done > 0) fake.Written.TrySetResult(true); }, incoming: files.Reader);
    fake.WaitForWriter = true;
    var overlap = await adapter.ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/kategorier/f" },
        http, null, default, item => files.Writer.TryWrite(item));
    files.Writer.TryComplete();
    Assert((await writer).ValidCount == 3 && !overlap.HasUncertainErrors && fake.ObservedWrite, "Writer did not overlap discovery");
    Assert(Directory.GetFiles(Path.Combine(pipelineRoot, "Nyheder og debat", "Film"), "*.strm", SearchOption.AllDirectories).Length == 1, "News folder mismatch");
    Directory.Delete(pipelineRoot, true);
    fake.WaitForWriter = false;
    config.WorkerCount = 1;
    fake.Peak = 0;
    await adapter.ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/kategorier/f" }, http, default);
    Assert(fake.Peak == 1, "Single-worker setting ignored");
    config.WorkerCount = 4;
    fake.Peak = 0;
    var throttled = await adapter.ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/liste/slow" }, http, default);
    Assert(throttled.IsPartial && throttled.RecommendedRetryDelay == TimeSpan.FromSeconds(80), "DR retry interval ignored");
    var all = new HashSet<string>();
    for (int round = 0; round < 3; round++)
    {
        // A new adapter on each pass proves the checkpoint does not live in adapter memory.
        var snapshots = new List<ScrapeProgressUpdate>();
        var batch = await new DrtvAdapter().ScrapeItemsAsync(source, http, snapshots.Add, default);
        Assert(snapshots.Any(p => p.CatalogFound == 45 && p.CatalogTotalKnown), "Catalog count not reported");
        Assert(snapshots.Last().CatalogProcessed == Math.Min((round + 1) * 20, 45), "Cumulative progress did not advance");
        Assert(snapshots.Last().CatalogValid == (round < 2 ? (round + 1) * 20 : 43), "Verified count incorrect");
        if (round < 2)
        {
            Assert(batch.RecommendedRetryDelay == TimeSpan.Zero, "Wrong normal batch pause");
            Assert(string.IsNullOrEmpty(batch.ErrorMessage), "Normal batch flagged as failure");
        }
        Assert(batch.IsPartial == (round < 2), "Unexpected partial state");
        foreach (var item in batch.ValidItems) Assert(all.Add(item.ItemId), "Repeated item " + item.ItemId);
        var exported = new List<int>();
        await Export(batch.ValidItems, batch.IsPartial || batch.HasUncertainErrors, batch.ValidKeys, batch.ProtectedKeys, (done, total, title, added, removed) => exported.Add(done));
        Assert(exported.Last() == batch.ValidItems.Count, "Export progress did not finish");
        if (round < 2) Assert(File.Exists(stale), "Partial sync deleted old title");
        source.SyncCycleKey = batch.CycleKey;
        source.SyncCatalogJson = batch.CatalogJson;
        source.SyncProcessedIds = batch.ProcessedIds;
        source.SyncValidKeys = batch.ValidKeys;
        source.SyncProtectedKeys = batch.ProtectedKeys;
        source.SyncHadUncertainErrors = batch.HasUncertainErrors;
    }
    Assert(fake.Peak == 4, "Expected four concurrent workers");
    Assert(all.Count == 43, "Expected 43 playable titles");
    Assert(fake.CatalogCalls == 1, "Catalog should be reused between batches");
    var stressFake = new MockDr();
    using (var stressHttp = new HttpClient(stressFake))
    {
        config.WorkerMode = "manual"; config.WorkerCount = 16;
        var stressSlots = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var stress = await new DrtvAdapter().ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv" },
            stressHttp, null, default, onWorker: (slot, job) => { if (!string.IsNullOrEmpty(job)) stressSlots.Enqueue(slot); });
        Assert(stress.CatalogProcessed == 20 && stressSlots.Distinct().Count() == 16 &&
            stressFake.Peak <= 16 && stressFake.Peak > 8, "16 workers must be real concurrent slots, not a cosmetic setting");
        config.WorkerCount = 4;
    }
    Assert(!File.Exists(stale), "Removed title not cleaned up");
    Assert(File.Exists(Path.Combine(Path.GetDirectoryName(stale)!, "manual.mp4")), "User media was deleted");
    Assert(File.Exists(uncertain), "Temporary error should preserve old title");
    Assert(!File.Exists(expired), "Confirmed unavailable title should be removed");
    Assert(Directory.GetFiles(root, "*.strm", SearchOption.AllDirectories).Length == 44, "Wrong final export count");
    config.PartialSyncBatchSize = 0;
    var unlimited = await adapter.ScrapeItemsAsync(new SourceEntry { Url = source.Url }, http, default);
    Assert(!unlimited.IsPartial && unlimited.ValidItems.Count == 43, "Zero batch did not process full list");
    config.ExcludedCategories.Add("nyhederogdebat");
    var filterSource = new SourceEntry { Url = "https://www.dr.dk/drtv/kategorier/f" };
    var filtered = await adapter.ScrapeItemsAsync(filterSource, http, default);
    Assert(filterSource.FoundCategories.Contains("f") && filterSource.FoundCategories.Contains("debat"), "Missing categories on source");
    Assert(filtered.ValidItems.Count == 2 && filtered.ValidItems.All(x => x.ItemId != "81"), "Excluded DR title");
    Assert(DrtvAdapter.Categories("/drtv/kategorier/film /kategorier/debat").Count() == 2, "Category discovery");
    var best = BestHls.Parse(new Uri("https://media.dr.dk/a/master.m3u8"), """
        #EXTM3U
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio",NAME="da",URI="sound.m3u8"
        #EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID="sub",NAME="da",URI="../sub.m3u8"
        #EXT-X-STREAM-INF:BANDWIDTH=420000,RESOLUTION=640x360
        low.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=2263000,RESOLUTION=1920x1080,AUDIO="audio",SUBTITLES="sub"
        high.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=1900000,RESOLUTION=1920x1080
        mid.m3u8
        """, adapter.IsAllowedStreamHost);
    Assert(best is {Height:1080, Kbps:2263} && !best.Playlist.Contains("low.m3u8") &&
        best.Playlist.Contains("https://media.dr.dk/a/high.m3u8") && best.Playlist.Contains("https://media.dr.dk/a/sound.m3u8")
        && best.Playlist.Contains("https://media.dr.dk/sub.m3u8"), "HLS quality or audio/subtitle loss");
    using var isoDuration = JsonDocument.Parse("""{"duration":"PT1H13M","productionYear":1999,"genres":[{"name":"Kultur"}]}""");
    var parsed = SourceMetadata.Read(isoDuration.RootElement);
    Assert(parsed.Fields["runtime"].Single() == "73" && parsed.Fields["genre"].Single() == "Kultur" && parsed.Year == 1999, "ISO duration / nested genre");
    var meta = await adapter.ReadRegisteredAsync("1", false, http, default);
    Assert(meta?.Year == 2025 && meta.Description == "Dansk & svensk", "DR year and description");
    meta!.UseRedirectEndpoint=false; meta.DirectStreamUrl="https://media.dr.dk/test.m3u8";
    var metadataRoot = Path.Combine(root,"metatest");
    await LibraryExporter.SyncSourceAsync(metadataRoot,"",source,new(){meta!},true,false,true,http,default);
    var nfo = Directory.GetFiles(metadataRoot,"*.nfo",SearchOption.AllDirectories).Single();
    var xml = System.Xml.Linq.XElement.Load(nfo);
    Assert(xml.Elements("genre").Count()==2 && xml.Element("actor")?.Element("role")?.Value == "Anna"
        && xml.Element("runtime")?.Value == "45" && xml.Element("director")?.Value == "Ida", "DR details missing");
    xml.Add(new System.Xml.Linq.XElement("custom","keep"));
    xml.Save(nfo);
    meta!.Metadata = new(); meta.Description = "";
    await LibraryExporter.SyncSourceAsync(metadataRoot,"",source,new(){meta},true,false,true,http,default);
    xml = System.Xml.Linq.XElement.Load(nfo);
    Assert(xml.Element("custom")?.Value == "keep" && xml.Elements("genre").Count()==2 && xml.Element("plot")?.Value=="Dansk & svensk","NFO preservation");
    Directory.Delete(metadataRoot,true);
    config.ExcludedCategories.Clear();
    var diag = new SourceEntry { Url = "https://www.dr.dk/drtv/liste/diagnostics" };
    config.PartialSyncBatchSize = 2;
    var diagnosticsProgress = new List<ScrapeProgressUpdate>();
    var first = await adapter.ScrapeItemsAsync(diag,http,diagnosticsProgress.Add,default);
    Assert(first.IsPartial && first.CatalogFailed == 0 && first.CatalogUnavailable == 2 &&
        first.CatalogDrm == 1 && first.CatalogMissingLink == 1 && first.ProtectedKeys.SequenceEqual(new[]{"drtv:92"}) &&
        first.InvalidDetails.Count == 0 && first.UnavailableDetails.Any(x => x.ItemId == "91" && x.Classification == "drm" && x.Reason.Contains("DRM-beskyttet HLS")) &&
        first.UnavailableDetails.Any(x => x.ItemId == "92" && x.Classification == "missing-link" && x.Reason.Contains("tom videoliste")) &&
        diagnosticsProgress.Any(x => x.LatestSkipped?.Contains("DRM-beskyttet HLS") == true && x.LatestError == null),
        "Availability issues must be classified separately from technical failures");
    diag.SyncProcessedIds = first.ProcessedIds;
    diag.SyncFailedIds = first.FailedIds;
    diag.SyncDrmIds = first.DrmIds;
    diag.SyncUnavailableIds = first.UnavailableIds;
    diag.SyncCycleKey = first.CycleKey;
    diag.SyncCatalogJson = first.CatalogJson;
    diag.SyncProtectedKeys = first.ProtectedKeys;
    var last = await new DrtvAdapter().ScrapeItemsAsync(diag,http,default);
    Assert(!last.IsPartial && last.CatalogProcessed == 4 && last.CatalogFailed == 0 && last.CatalogValid == 1 &&
        last.CatalogUnavailable == 3 && last.CatalogDrm == 1 && last.CatalogMissingLink == 2 &&
        last.UnavailableDetails.Single().Reason.Contains("DASH-format") && !last.HasUncertainErrors && last.CatalogWarning == "",
        "Resumed counts must include previous availability outcomes and stay separate from technical errors");
    diag.SyncDrmIds.Clear();
    diag.SyncUnavailableIds.Clear();
    var legacy = await adapter.ScrapeItemsAsync(diag,http,default);
    Assert(legacy.CatalogUnclassified == 2 && legacy.CatalogProcessed == 4, "Unknown old outcomes should be explicit");
    var mosaic = await adapter.ResolveStreamAsync("99",http,default);
    Assert(!mosaic.Success && !mosaic.IsConfirmedUnavailable && mosaic.UnavailableKind == StreamUnavailableKind.Drm && mosaic.Error.Contains("DRM-beskyttet HLS")
        && mosaic.Error.Contains("tom videoliste"), "A mixed DRM and empty result must stay protected");
    var drmGone = await adapter.ResolveStreamAsync("100",http,default);
    Assert(!drmGone.Success && drmGone.IsConfirmedUnavailable && drmGone.UnavailableKind == StreamUnavailableKind.Drm &&
        drmGone.Error == "Ingen brugbar HLS · DRM-beskyttet HLS · 404/410 på nogle kvaliteter",
        "DRM-only and confirmed missing resolutions must not be exported");
    var malformed = await adapter.ResolveStreamAsync("103",http,default);
    Assert(!malformed.Success && !malformed.IsConfirmedUnavailable && malformed.UnavailableKind == StreamUnavailableKind.None &&
        malformed.Error.Contains("ukendt svarformat"), "A malformed response is technical even when another rendition reports DRM");
    config.PartialSyncBatchSize = 0;
    var metadataMissing = await adapter.ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/liste/metadatamissing" },http,default);
    Assert(metadataMissing.CatalogFailed == 1 && metadataMissing.ProtectedKeys.SequenceEqual(new[] {"drtv:101"}),
        "A metadata 404 alone must not prune a previous export");
    var timeout = await adapter.ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/liste/timeout" },http,default);
    Assert(timeout.IsPartial && timeout.RecommendedRetryDelay > TimeSpan.Zero && timeout.ProcessedIds.Count == 0 &&
        timeout.ErrorMessage.Contains("timeout"), "A per-item HTTP timeout must pause without advancing the checkpoint");
    var obsolete = new SourceEntry { Url = "https://www.dr.dk/drtv/liste/obsolete" };
    var incomplete = await adapter.ScrapeItemsAsync(obsolete,http,default);
    Assert(!incomplete.IsPartial && incomplete.HasUncertainErrors &&
        !incomplete.HasOnlyRetiredListWarnings && incomplete.CatalogWarning.Contains("Unknown list") && incomplete.CatalogWarning.Contains("[liste stale]") &&
        incomplete.CatalogWarning.Contains("HTTP 500") &&
        incomplete.ValidItems.Select(x => x.ItemId).OrderBy(x => x).SequenceEqual(new[] {"96","97"}),
        "Obsolete lists and a later server error must not stop other lists or authorize cleanup");
    var inline = await adapter.ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/liste/prefetch" },http,default);
    Assert(inline.HasUncertainErrors && inline.HasOnlyRetiredListWarnings && inline.CatalogWarning.Contains("[liste stale]") &&
        !inline.CatalogWarning.Contains("[liste prefetched]") &&
        inline.ValidItems.Select(x => x.ItemId).OrderBy(x => x).SequenceEqual(new[] {"104","105"}),
        "Inline page must supersede its reference; still report actual retired lists and preserve missing titles");
    // Dec 22 physical log: exact anonymous Bookmarks widget is not a
    // missing public catalogue list. Real public lists must still be verified.
    var bookmarkProgress = new List<ScrapeProgressUpdate>();
    var bookmarks = await adapter.ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/liste/bookmark-fixture" },
        http, bookmarkProgress.Add, default);
    Assert(!bookmarks.IsPartial && !bookmarks.HasUncertainErrors && bookmarks.CatalogWarning == "" &&
        bookmarks.CatalogProcessed == 3 && bookmarks.CatalogValid == 3 &&
        bookmarks.ValidItems.Select(x => x.ItemId).OrderBy(x => x).SequenceEqual(new[] {"104","105","106"}) &&
        fake.BookmarkCalls == 0 && bookmarkProgress.Last().CatalogTotalKnown,
        "An exact anonymous Bookmarks placeholder must not block a verified public inventory");
    var bookmarksRealError = await adapter.ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/liste/bookmark-error-fixture" },http,default);
    Assert(bookmarksRealError.HasUncertainErrors && bookmarksRealError.HasOnlyRetiredListWarnings &&
        bookmarksRealError.CatalogWarning.Contains("[liste Bookmarks-public]") &&
        !bookmarksRealError.CatalogWarning.Contains("[liste Bookmarks]") && fake.BookmarkCalls == 0,
        "Similar-named real lists must still report their 404 and protect unseen items");
    var emptyBookmarks = await adapter.ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/liste/bookmark-empty-fixture" },http,default);
    Assert(emptyBookmarks.HasUncertainErrors && emptyBookmarks.CatalogProcessed == 0 && fake.BookmarkCalls == 0,
        "A catalogue consisting solely of the excluded placeholder is not proof of an empty public catalogue");
    var actualBookmarks = await adapter.ScrapeItemsAsync(new SourceEntry { Url = "https://www.dr.dk/drtv/liste/bookmark-data-fixture" },http,default);
    Assert(actualBookmarks.HasUncertainErrors && actualBookmarks.CatalogWarning.Contains("[liste Bookmarks]") &&
        actualBookmarks.ValidItems.Any(x => x.ItemId == "104") && fake.BookmarkCalls == 1,
        "An actual populated inline list named Bookmarks with unverified pages is not an empty placeholder");

    var staleResume = new SourceEntry { Url = "https://www.dr.dk/drtv/liste/prefetch" };
    config.PartialSyncBatchSize = 1;
    var staleFirst = await adapter.ScrapeItemsAsync(staleResume,http,default);
    Assert(staleFirst.IsPartial && staleFirst.HasOnlyRetiredListWarnings, "Stale list first batch");
    staleResume.SyncCatalogWarning = staleFirst.CatalogWarning;
    staleResume.SyncHasOnlyRetiredListWarnings = staleFirst.HasOnlyRetiredListWarnings;
    staleResume.SyncHadUncertainErrors = staleFirst.HasUncertainErrors;
    staleResume.SyncCycleKey = staleFirst.CycleKey;
    staleResume.SyncCatalogJson = staleFirst.CatalogJson;
    staleResume.SyncProcessedIds = staleFirst.ProcessedIds;
    staleResume.SyncValidKeys = staleFirst.ValidKeys;
    var staleResumedProgress = new List<ScrapeProgressUpdate>();
    var staleLast = await adapter.ScrapeItemsAsync(staleResume,http,staleResumedProgress.Add,default);
    Assert(!staleLast.IsPartial && staleLast.HasOnlyRetiredListWarnings && staleLast.HasUncertainErrors &&
        staleLast.CatalogProcessed == 2 && staleLast.CatalogValid == 2 && staleResumedProgress.All(p => !p.CatalogTotalKnown),
        "A resumed incomplete inventory is still not known or eligible for broad cleanup");
    config.PartialSyncBatchSize = 0;
    fake.Repaired = true;
    var repaired = await adapter.ScrapeItemsAsync(obsolete,http,default);
    Assert(!repaired.HasUncertainErrors &&
        repaired.ValidItems.Select(x => x.ItemId).OrderBy(x => x).SequenceEqual(new[] {"95","96","97","98"}),
        "A new scan must recover titles when previously failed lists are repaired");
    var enriched = await adapter.ReadRegisteredAsync("777",false,http,default);
    Assert(enriched?.Metadata.Fields["mpaa"].Single() == "7 år" &&
        enriched.Metadata.Fields["genre"].Single() == "Dokumentar" && enriched.Description == "Dansk programtekst",
        "Nested classification and correct program page must be merged");
    enriched!.DirectStreamUrl = "https://media.dr.dk/test.m3u8";
    enriched.UseRedirectEndpoint = false;
    await LibraryExporter.SyncSourceAsync(metadataRoot,"",source,new(){enriched},true,false,true,http,default);
    var written = System.Xml.Linq.XElement.Load(Directory.GetFiles(metadataRoot,"*.nfo",SearchOption.AllDirectories).Single());
    Assert(written.Element("plot")?.Value == "Dansk programtekst" && written.Element("mpaa")?.Value == "7 år"
        && written.Element("genre")?.Value == "Dokumentar", "Expected all three fields in NFO");
    Directory.Delete(metadataRoot,true);
    var shared = new SourceEntry {Name = "Shared"};
    await LibraryExporter.SyncSourceAsync(root, "", shared, new() {Item("1")}, true, false, true, http, default);
    await Export(new(), false);
    Assert(Directory.GetFiles(root, "*.strm", SearchOption.AllDirectories).Length == 1, "Deleted shared title");
    Console.WriteLine("PASS: checkpoint, three batches, confirmed expiry, transient protection, user-file safety");
}
finally { Directory.Delete(root, true); }

sealed class MockDr : HttpMessageHandler
{
    public int CatalogCalls { get; private set; }
    public int BookmarkCalls { get; private set; }
    public bool WaitForWriter, ObservedWrite, Repaired;
    public TaskCompletionSource<bool> Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Peak;
    private int active;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var path = request.RequestUri!.AbsolutePath;
        string json;
        var status = HttpStatusCode.OK;
        var query = Uri.UnescapeDataString(request.RequestUri.Query);
        if (query.Contains("path=/liste/slow&"))
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(80));
            return response;
        }
        if (WaitForWriter && path.EndsWith("/lists/abc"))
            ObservedWrite = await Written.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        if (path.EndsWith("/items/777") && query.Contains("expand=all"))
            json = """{"id":"777","type":"movie","title":"Testfilm","path":"/drtv/program/testfilm_777","customFields":{"AgeLimit":{"value":7}}}""";
        else if (path.EndsWith("/page") && query.Contains("path=/program/testfilm_777&"))
            json = """{"entries":[{"item":{"id":"888","description":"Forkert titel"}},{"item":{"id":"777","description":{"da-DK":"Dansk programtekst"},"metadata":{"Genres":[{"name":"Dokumentar"}]}}}]}""";
        else if (path.EndsWith("/page") && query.Contains("path=/kategorier/nyhederogdebat&"))
            json = """{"items":[{"id":"81","type":"movie"}]}""";
        else if (path.EndsWith("/page") && query.Contains("path=/kategorier/f&"))
            json = """{"navigation":{"path":"/drtv/kategorier/debat"},"sections":[{"entries":[{"list":{"id":"abc","items":[{"item":{"id":81,"type":"movie","genre":"Sport"}}],"paging":{"page":1,"totalPages":2}}},{"link":{"path":"/drtv/liste/film"}}]}]}""";
        else if (path.EndsWith("/page") && query.Contains("path=/liste/film&"))
            json = """{"items":[{"id":"81","type":"movie"},{"itemId":"82","itemType":"program"}]}""";
        else if (path.EndsWith("/lists/abc") && query.Contains("page=2&"))
            json = """{"items":[{"item":{"id":"83","type":"movie"}}]}""";
        else if (path.EndsWith("/page") && query.Contains("path=/liste/timeout&"))
            json = """{"items":[{"id":"102","type":"movie"}]}""";
        else if (path.EndsWith("/items/102"))
            throw new TaskCanceledException("Synthetic client timeout");
        else if (path.EndsWith("/page") && query.Contains("path=/liste/metadatamissing&"))
            json = """{"items":[{"id":"101","type":"movie"}]}""";
        else if (path.EndsWith("/items/101"))
        {
            status = HttpStatusCode.NotFound;
            json = "{}";
        }
        else if (path.EndsWith("/page") && query.Contains("path=/liste/bookmark-fixture&"))
            json = """{"sections":[{"listId":"Bookmarks"},{"list":{"id":"bOoKmArKs","items":[],"paging":{"page":1,"totalPages":1}}},{"listId":"bookmark-real"},{"listId":"prefetched"},{"list":{"id":"prefetched","items":[{"id":"104","type":"movie"}],"paging":{"totalPages":2}}}]}""";
        else if (path.EndsWith("/page") && query.Contains("path=/liste/bookmark-error-fixture&"))
            json = """{"sections":[{"listId":"Bookmarks"},{"listId":"Bookmarks-public"}],"items":[{"id":"104","type":"movie"}]}""";
        else if (path.EndsWith("/page") && query.Contains("path=/liste/bookmark-empty-fixture&"))
            json = """{"sections":[{"listId":"Bookmarks"}]}""";
        else if (path.EndsWith("/page") && query.Contains("path=/liste/bookmark-data-fixture&"))
            json = """{"sections":[{"listId":"Bookmarks"},{"list":{"id":"Bookmarks","items":[{"id":"104","type":"movie"}],"paging":{"page":1,"totalPages":2}}}]}""";
        else if (path.EndsWith("/lists/Bookmarks",StringComparison.OrdinalIgnoreCase) || path.EndsWith("/lists/Bookmarks-public"))
        {
            if (path.EndsWith("/lists/Bookmarks",StringComparison.OrdinalIgnoreCase)) BookmarkCalls++;
            status = HttpStatusCode.NotFound;
            json = """{"message":"Unknown list"}""";
        }
        else if (path.EndsWith("/lists/bookmark-real"))
            json = """{"items":[{"id":"106","type":"movie"}]}""";
        else if (path.EndsWith("/page") && query.Contains("path=/liste/obsolete&"))
            json = """{"sections":[{"listId":"stale"},{"listId":"temporary"},{"listId":"active"}],"items":[{"id":"96","type":"movie"}]}""";
        else if (path.EndsWith("/page") && query.Contains("path=/liste/prefetch&"))
            json = """{"sections":[{"listId":"prefetched"},{"list":{"id":"prefetched","items":[{"id":"104","type":"movie"}],"paging":{"page":1,"totalPages":2}}},{"listId":"stale"}]}""";
        else if (path.EndsWith("/lists/prefetched"))
        {
            status = query.Contains("page=2&") ? HttpStatusCode.OK : HttpStatusCode.NotFound;
            json = status == HttpStatusCode.OK ? """{"items":[{"id":"105","type":"movie"}]}""" : """{"message":"Unknown list"}""";
        }
        else if (path.EndsWith("/lists/stale"))
        {
            status = Repaired ? HttpStatusCode.OK : HttpStatusCode.NotFound;
            json = Repaired ? """{"items":[{"id":"95","type":"movie"}]}""" : """{"message":"Unknown list"}""";
        }
        else if (path.EndsWith("/lists/temporary"))
        {
            status = Repaired ? HttpStatusCode.OK : HttpStatusCode.InternalServerError;
            json = Repaired ? """{"items":[{"id":"98","type":"movie"}]}""" : """{"message":"Internal error"}""";
        }
        else if (path.EndsWith("/lists/active"))
            json = """{"items":[{"id":"97","type":"movie"}]}""";
        else if (path.EndsWith("/page") && query.Contains("path=/liste/diagnostics&"))
            json = """{"items":[{"id":"91","type":"movie"},{"id":"92","type":"movie"},{"id":"93","type":"movie"},{"id":"94","type":"movie"}]}""";
        else if (path.EndsWith("/page"))
        {
            CatalogCalls++;
            json = JsonSerializer.Serialize(new { list = new { id = "test", items = Enumerable.Range(1,45).Select(i => new { id = i.ToString(), type = "movie" }) } });
        }
        else if (path.EndsWith("/videos"))
        {
            if (path.Contains("/44/")) status = HttpStatusCode.InternalServerError;
            if (path.Contains("/45/") || (path.Contains("/100/") && !query.Contains("resolution=HD-1080")))
                status = HttpStatusCode.NotFound;
            json = path.Contains("/91/") ? """[{"url":"https://media.dr.dk/test.m3u8","format":"hls","drm":"Widevine"}]"""
                : path.Contains("/103/") && !query.Contains("resolution=HD-1080") ? "{}"
                : path.Contains("/100/") || ((path.Contains("/99/") || path.Contains("/103/")) && query.Contains("resolution=HD-1080")) ? """[{"url":"https://media.dr.dk/test.m3u8","format":"hls","drm":"PlayReady"}]"""
                : path.Contains("/92/") || path.Contains("/99/") ? "[]"
                : path.Contains("/93/") ? """[{"url":"https://media.dr.dk/test.mpd","format":"dash","drm":"None"}]"""
                : path.Contains("/94/") ? """[{"url":"https://media.dr.dk/test.m3u8","format":"hls","drm":false}]"""
                : """[{"url":"https://media.dr.dk/test.m3u8","format":"hls","drm":"None"}]""";
        }
        else
        {
            var id = path.Split('/').Last();
            json = JsonSerializer.Serialize(new { id, type = "movie", title = "Film " + id,
                productionYear = id=="1" ? 2025 : 0, longDescription = "<p>Dansk &amp; svensk</p>",
                genres = id == "81" ? Array.Empty<string>() : new[]{"Drama","Krimi"}, cast = new[]{new {name="Eva",character="Anna"}},
                directors = new[]{"Ida"},durationInSeconds=2700 });
        }
        if (path.EndsWith("/videos"))
        {
            lock (this) { active++; Peak = Math.Max(Peak, active); }
            try { await Task.Delay(20, token); }
            finally { lock (this) active--; }
        }
        return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
