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
var indexPath = Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"),"index.json");
try
{
    await LatestMoviesIndex.MergeAsync(indexPath,[new(1,"Example","2025","7.0",false,true)],default);
    await LatestMoviesIndex.MergeAsync(indexPath,[new(1,"Example","","",true,false),new(2,"Example","2026","",false,true)],default);
    var saved = await LatestMoviesIndex.ReadAsync(indexPath,default);
    Assert(saved.Length == 2 && saved[1].Year == "2025" && saved[1].Detail && saved[1].Latest,"123Movies index merge");
    await LatestMoviesIndex.MergeAsync(indexPath,[new(1,"Example","2025","",false,false,true)],default);
    var refreshed = await LatestMoviesIndex.MergeAsync(indexPath,[new(2,"Example","2026","",false,true)],default,true);
    var folder123 = Path.GetDirectoryName(indexPath)!;
    var both = await LatestMoviesIndex.MergeAsync(indexPath,[new(1,"Series","2024","7.2",false,false,Series:true,Plot:"A & B",Genres:"Drama|Action",Episodes:[new(999,2,7,"Example & title","Plot","2026-10-01",24,"")])],default,output:folder123);
    var seriesFile = Path.Combine(folder123,"123MoviesPlay","Serier","tmdb-1","tvshow.nfo");
    Assert(both.Length == 3 && File.Exists(Path.Combine(folder123,"123MoviesPlay","Film","tmdb-1","movie.nfo"))
        && System.Xml.Linq.XElement.Load(seriesFile).Elements("genre").Count()==2,"Separate 123Movies folders");
    var batch = await LatestMoviesIndex.MergeAsync(indexPath,[new(3,"Batch","2026","",false,false)],default,output:folder123,incremental:true);
    Assert(batch.Length==4 && File.Exists(Path.Combine(folder123,"123MoviesPlay","Film","tmdb-3","movie.nfo")),"Incremental catalog");
    var seriesTarget = LatestMoviesIndex.Targets(both.Single(x=>x.Series),folder123,["1:2:7","1","1:2:../","2:1:3"]).Single();
    Assert(seriesTarget.File.EndsWith(Path.Combine("Serier","tmdb-1","Season 02","S02E07.strm")) &&
        !LatestMoviesIndex.ValidKey("1:1:0"), "Vidy episode folder and key validation");
    var episodeXml = System.Xml.Linq.XElement.Load(Path.ChangeExtension(seriesTarget.File,".nfo"));
    Assert(episodeXml.Element("title")?.Value=="Example & title" && episodeXml.Element("episode")?.Value=="7" &&
        episodeXml.Element("aired")?.Value=="2026-10-01","Episode data next to stream");
    Assert(LatestMoviesIndex.ValidPlaylist("#EXTM3U\n#EXT-X-MAP:URI=\"https://olivewave.top/init.mp4\"\n#EXTINF:7,\nhttps://olivewave.top/file.m4s\n#EXT-X-ENDLIST"),"Series segment host");
    File.WriteAllText(seriesTarget.File,"manual");
    Assert(LatestMoviesIndex.Targets(both.Single(x=>x.Series),folder123,null).Single().File == seriesTarget.File,"Scheduled episode lookup");
    File.Delete(seriesTarget.File);
    var manual = Path.Combine(folder123,"123MoviesPlay","Film","tmdb-1","movie.strm");
    File.WriteAllText(manual,"manual");
    var protectedRows = await LatestMoviesIndex.Streams(indexPath,folder123,null,true,default);
    Assert(protectedRows.Length==1 && File.ReadAllText(manual)=="manual","Protect manually created stream");
    Assert(LatestMoviesIndex.ValidPlaylist("#EXTM3U\n#EXTINF:7,\nhttps://fastlamp.top/video.m4s\n#EXT-X-ENDLIST") &&
        !LatestMoviesIndex.ValidPlaylist("#EXTM3U\n#EXTINF:7,\nhttp://localhost/test\n#EXT-X-ENDLIST"),"Validate HLS hosts");
    Assert(refreshed.Single(x => x.Latest).Id == 2 && refreshed.Single(x => x.Search).Id == 1 &&
        refreshed.Single(x => x.Detail).Id == 1,"Refresh latest without deleting search history metadata");
}
finally { if (File.Exists(indexPath)) Directory.Delete(Path.GetDirectoryName(indexPath)!,true); }
using var movieHttp = new HttpClient(new MoviePages());
var movieSource = new StreamImdbAdapter(movieHttp);
var movieScan = await movieSource.ScrapeItemsAsync(new SourceEntry { Url = "https://streamimdb.ru/" },movieHttp,default);
Assert(movieScan.DiscoveredTotal == 2 && movieScan.ValidItems.Single().Height == 1080 &&
    movieScan.ValidItems.Single().Title == "Example" && movieScan.CatalogFailed == 1, "StreamIMDB catalog and HLS");
Assert(!movieSource.CanHandle("https://streamimdb.ru.example/movie/abc") &&
    !movieSource.IsAllowedStreamHost("https://streamimdb.ru@localhost/film.m3u8"), "StreamIMDB origins");
var deniedScan = await movieSource.ScrapeItemsAsync(new SourceEntry { Url = "https://streamimdb.ru/movie/blocked" },movieHttp,default);
Assert(deniedScan.AbortExport && deniedScan.ErrorMessage.Contains("451"),"StreamIMDB preserve on 451");
var playbackResult = await movieSource.Playback("abc-example",default);
Assert(playbackResult.Best?.Playlist.Contains("https://streamimdb.ru/media/full.m3u8") == true,"StreamIMDB fresh playback");
foreach (var sampleId in new[] { "config", "frame", "lazy" })
{
    var direct = await movieSource.Playback(sampleId,default);
    Assert(direct.Best?.Playlist.Contains("https://streamimdb.ru/media/segment.ts") == true &&
        direct.Best.Height == 0, "StreamIMDB direct playlist " + sampleId);
}
var paper = await movieSource.Playback("8ksav-paper-tiger",default);
Assert(paper.Best?.Height == 1080,"Movie player selected over background trailer");
var emptyPlayer = await movieSource.Playback("empty-player",default);
Assert(!emptyPlayer.Result.Success && emptyPlayer.Result.Error.StartsWith("Filmafspilleren er hentet"),"Trailer must not cause external iframe warning");
foreach (var key in new[] { "mp4", "dash", "webm", "mkv", "avi", "mov", "m4v" })
{
    var video = await movieSource.Playback(key,default);
    Assert(video.Result.Success && video.Best == null, "Video source " + key);
}
foreach (var key in new[] { "fake", "protected", "va", "denied" })
{
    var rejected = await movieSource.Playback(key,default);
    Assert(!rejected.Result.Success && (key != "va" || rejected.Result.Error.Contains("VA-afspiller")), "Reject " + key);
}
var outsidePlayer = await movieSource.Playback("external",default);
Assert(!outsidePlayer.Result.Success && outsidePlayer.Result.Error.Contains("Ekstern iframe"),"StreamIMDB external iframe");
var brokenPlaylist = await movieSource.Playback("broken",default);
Assert(!brokenPlaylist.Result.Success && brokenPlaylist.Result.Error.Contains("anden vært"),"StreamIMDB reject cross-host media");
var fm = FMoviesCatalog.Parse("""
    <a href="/movies/proxies-2026-V1623160S/">Proxies <span>MOVIE</span></a>
    <a href="/movies/proxies-2026-V1623160S/">Watch Movie</a>
    <a href="https://fmovies24.click/movies/dune-2021-V438631S/"><span>2021</span><h2>Dune</h2></a>
    <a href="/serie/438631/test/">Test <span>SERIE</span></a>
    <a href="/movies/proxies-2026-V1623160S/play/#video-player">Play</a>
    <a href="https://example.org/movies/other-2026-V550S/">Other</a>
    <a data-href="/movies/advert-2026-V551S/">Advert</a>
    <script><a href="/movies/fake-2026-V123S/">Fake</a></script>
    <video src="https://example.org/intro.mp4"></video>
    """);
Assert(fm.Length == 3 && fm[0].Title == "Dune" && fm[0].Year == "2021" &&
    fm[1].Title == "Proxies" && fm[2].Kind == "Serie", "FMovies24 index and media isolation");
var catalogFilms = HdfCatalog.Parse("""
    <a href="/movies/dune-part-three-F1170608S/">Dune: Part Three <span>FILME</span></a>
    <a href="/movies/dune-part-three-F1170608S/">Watch Movie</a>
    <a href="https://hdfmovies.com/movies/spider-man-brand-new-day-F969681S/"><img src="photo"></a>
    <a href="https://example.org/movies/other-F550S/">Other</a>
    <script><a href="/movies/fake-F123S/">Fake</a></script>
    <a href="/tv/series-F123S/">TV</a>
    """);
Assert(catalogFilms.Length == 2 && catalogFilms[0].Title == "Dune: Part Three" && catalogFilms[1].Id == "969681", "HDF catalog parsing");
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
    Assert(workerEvents.Count(e => e.Activity.StartsWith("Metadata")) == 3 &&
        workerEvents.Count(e => e.Activity.StartsWith("Stream")) == 3 &&
        workerEvents.Select(e => e.Slot).Distinct().Count() == 2 &&
        workerEvents.GroupBy(e => e.Slot).All(g => g.Last().Activity.Length == 0), "Live worker status did not reset");
    Assert(category.ValidItems.Select(x => x.ItemId).OrderBy(x => x).SequenceEqual(new[] { "81", "82", "83" }), "Category discovery failed");
    Assert(category.ValidItems.Single(x => x.ItemId == "81").Metadata.Fields["genre"].Single() == "Sport", "Catalog genre fallback");
    Assert(fake.Peak == 2, "Expected two concurrent workers");
    Assert(category.ValidItems.Single(x => x.ItemId == "81").IsNews == true, "Missing news membership");
    Assert(category.ValidItems.Single(x => x.ItemId == "82").IsNews == false, "Unrelated movie marked as news");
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
    var first = await adapter.ScrapeItemsAsync(diag,http,default);
    Assert(first.IsPartial && first.CatalogFailed == 2 && first.ProtectedKeys.Count == 2 &&
        first.InvalidDetails.Any(x => x.Contains("DRM-beskyttet HLS")) &&
        first.InvalidDetails.Any(x => x.Contains("tom videoliste")), "Stream failure classifications");
    diag.SyncProcessedIds = first.ProcessedIds;
    diag.SyncFailedIds = first.FailedIds;
    diag.SyncCycleKey = first.CycleKey;
    diag.SyncCatalogJson = first.CatalogJson;
    diag.SyncProtectedKeys = first.ProtectedKeys;
    var last = await new DrtvAdapter().ScrapeItemsAsync(diag,http,default);
    Assert(!last.IsPartial && last.CatalogProcessed == 4 && last.CatalogFailed == 3 && last.CatalogValid == 1 &&
        last.InvalidDetails.Single().Contains("DASH-format") && !last.HasUncertainErrors && last.CatalogWarning == "",
        "Resumed counts must include previous errors and separate them from catalog errors");
    diag.SyncFailedIds.Clear();
    var legacy = await adapter.ScrapeItemsAsync(diag,http,default);
    Assert(legacy.CatalogUnclassified == 2 && legacy.CatalogProcessed == 4, "Unknown old outcomes should be explicit");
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
    public bool WaitForWriter, ObservedWrite;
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
            if (path.Contains("/45/")) status = HttpStatusCode.NotFound;
            json = path.Contains("/91/") ? """[{"url":"https://media.dr.dk/test.m3u8","format":"hls","drm":"Widevine"}]"""
                : path.Contains("/92/") ? "[]"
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

sealed class MoviePages : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
    {
        if (request.RequestUri!.Host != "streamimdb.ru") throw new Exception("Unexpected host");
        if (request.RequestUri!.AbsolutePath.StartsWith("/files/"))
        {
            if (request.Headers.Range == null) throw new Exception("Missing range");
            var ext = Path.GetExtension(request.RequestUri.AbsolutePath);
            byte[] data = ext switch
            {
                ".webm" or ".mkv" => new byte[] { 0x1a,0x45,0xdf,0xa3,0,0,0,0,0,0,0,0 },
                ".avi" => Encoding.ASCII.GetBytes("RIFF0000AVI "),
                _ => Encoding.ASCII.GetBytes("0000ftypisom")
            };
            var file = new ByteArrayContent(data);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = file });
        }
        string? body = request.RequestUri.AbsolutePath switch
        {
            "/" => "<a href='/movie/abc-example'>Film</a><a href='/movie/abc-example'>Duplicate</a><a href='/movie/clip'>Clip</a>",
            "/movie/abc-example" => "<title>Watch Example (2025) Online Free | StreamIMDB</title><video><source src='/media/master.m3u8'></video>",
            "/movie/clip" => "<video src='intro.mp4'></video><script><source src='/media/master.m3u8'></script>",
            "/movie/blocked" => null,
            "/movie/mp4" or "/movie/webm" or "/movie/mkv" or "/movie/avi" or "/movie/mov" or "/movie/m4v" =>
                "<video src='/files/movie." + request.RequestUri.Segments.Last() + "'></video>",
            "/movie/fake" => "<video src='/fake.mp4'></video>",
            "/fake.mp4" => "<html>login required</html>",
            "/movie/denied" => "<video src='/movie/blocked.mp4'></video>",
            "/movie/blocked.mp4" => null,
            "/movie/va" => "<iframe id='cbMoviePlayer' data-src='/embed/movie/va'></iframe>",
            "/embed/movie/va" => "<iframe id='pf' data-api='/embed/va_src.php?path=movie'></iframe>",
            "/movie/dash" => "<video src='/manifest.mpd'></video>",
            "/manifest.mpd" => "<MPD><Period><AdaptationSet contentType='video'><Representation><BaseURL>stream.mp4</BaseURL></Representation></AdaptationSet></Period></MPD>",
            "/movie/protected" => "<video src='/protected.mpd'></video>",
            "/protected.mpd" => "<MPD><ContentProtection/><Representation mimeType='video/mp4'><BaseURL>stream.mp4</BaseURL></Representation></MPD>",
            "/movie/8ksav-paper-tiger" => """
                <iframe id="cbBgTrailer" src="https://www.youtube.com/embed/example"></iframe>
                <iframe id="cbMoviePlayer"
                        src=""
                        data-src="/embed/movie/1381273"
                        title="Paper Tiger player"></iframe>
                """,
            "/embed/movie/1381273" => "<video src='/media/master.m3u8'></video>",
            "/movie/empty-player" => "<iframe id='cbBgTrailer' src='https://example.net/trailer'></iframe><iframe id='cbMoviePlayer' src='' data-src='/embed/movie/123'></iframe>",
            "/embed/movie/123" => "<html></html>",
            "/movie/config" => """<script type="application/json">{"contentUrl":"\/media\/full.m3u8?x=1\u0026y=2"}</script>""",
            "/movie/frame" => "<iframe src='/embed/123'></iframe>",
            "/embed/123" => "<video data-src='../media/full.m3u8'></video>",
            "/movie/lazy" => "<div data-hls='/missing.m3u8'></div><div data-file='/media/full.m3u8'></div>",
            "/missing.m3u8" => "<html>Not a playlist</html>",
            "/movie/external" => "<iframe src='https://example.net/embed/test'></iframe>",
            "/movie/broken" => "<video src='/broken.m3u8'></video>",
            "/broken.m3u8" => "#EXTM3U\n#EXTINF:5,\nhttps://example.net/stream.ts\n#EXT-X-ENDLIST",
            "/media/master.m3u8" => "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=400000,RESOLUTION=640x360\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1920x1080\nfull.m3u8",
            "/media/full.m3u8" => "#EXTM3U\n#EXT-X-TARGETDURATION:10\n#EXTINF:10,\nsegment.ts\n#EXT-X-ENDLIST",
            _ => throw new Exception("Unexpected path")
        };
        return Task.FromResult(new HttpResponseMessage(body == null ? (HttpStatusCode)451 : HttpStatusCode.OK)
            { Content = new StringContent(body ?? "") });
    }
}
