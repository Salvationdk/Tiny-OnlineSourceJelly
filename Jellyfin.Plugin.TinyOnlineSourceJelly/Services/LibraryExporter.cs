using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

public class ExportSummary
{
    public int ValidCount { get; set; }

    public int AddedCount { get; set; }

    public int RemovedCount { get; set; }
}

public class ExportedEntry
{
    public string Kind { get; set; } = "Movie";

    public string ItemDir { get; set; } = string.Empty;

    public string FileBase { get; set; } = string.Empty;

    public string SeriesDir { get; set; } = string.Empty;

    public string SeasonDir { get; set; } = string.Empty;

    public string SeriesIdentity { get; set; } = string.Empty;
}

public static partial class LibraryExporter
{
    private const string StateDirName = ".tinyonlinesource-state";
    private const string MoviesFolderName = "Film";
    private const string SeriesFolderName = "Serier";

    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly char[] ExtraInvalidChars = new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };

    public static async Task<ExportSummary> SyncSourceAsync(
        string outputRoot,
        string serverBaseUrl,
        SourceEntry source,
        List<MediaItemInfo> validItems,
        bool separateMoviesAndSeriesFolders,
        bool removeInvalid,
        bool preserveUnseenPrevious,
        HttpClient http,
        CancellationToken cancellationToken,
        IEnumerable<string>? cycleValidKeys = null,
        IEnumerable<string>? protectedKeys = null,
        Action<int, int, string, int, int>? onProgress = null,
        System.Threading.Channels.ChannelReader<MediaItemInfo>? incoming = null,
        IEnumerable<string>? confirmedUnavailableKeys = null,
        Action<string>? onWriter = null, SyncRunControl? control = null,
        int exportWorkerCount = 1, Action<int, string, string>? onExportWorker = null)
    {
        void SharedWriter(string activity)
        {
            onWriter?.Invoke(activity);
            onExportWorker?.Invoke(0, string.Empty, activity);
        }
        using var writerScope = onWriter == null && onExportWorker == null ? null : new WriterScope(SharedWriter);
        var summary = new ExportSummary { ValidCount = validItems.Count };
        var sep = Path.DirectorySeparatorChar;
        var rootFull = Path.GetFullPath(outputRoot);
        var rootPrefix = rootFull.EndsWith(sep) ? rootFull : rootFull + sep;
        var stateDir = Path.Combine(rootFull, StateDirName);
        var safeSourceFile = $"{SanitizeName(source.Id, "source", 48)}.json";
        var statePath = Path.Combine(stateDir, safeSourceFile);

        Dictionary<string, ExportedEntry> previous;
        HashSet<string> otherPaths;
        using (await SyncRunControl.EnterAsync(control, cancellationToken).ConfigureAwait(false))
        {
            Directory.CreateDirectory(rootFull);
            Directory.CreateDirectory(stateDir);
            SharedWriter("Læser eksisterende eksportregister");
            previous = LoadState(statePath);
            otherPaths = LoadOtherSourcePaths(stateDir, statePath);
        }
        var current = new Dictionary<string, ExportedEntry>(previous, StringComparer.Ordinal);
        var writtenSeries = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var writtenSeasons = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        var cleanBaseUrl = serverBaseUrl.TrimEnd('/');
        var sourceFolder = SanitizeName(source.Name, "Kilde", 60);
        var activeKeysThisRun = new HashSet<string>(cycleValidKeys ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        activeKeysThisRun.UnionWith(protectedKeys ?? Enumerable.Empty<string>());

        var exportedCount = 0;
        using var pool = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var registryLock = new object();
        var reserved = new List<WorkReservation>();
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var directories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var legacySeries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unverifiedSeries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, entry) in previous)
        {
            if (key.StartsWith("retired:", StringComparison.Ordinal)) continue;
            files.TryAdd(EntryPath(entry), key);
            if (entry.Kind == "Movie") directories.TryAdd(entry.ItemDir, key);
            else if (!string.IsNullOrEmpty(entry.SeriesIdentity))
                directories.TryAdd(entry.SeriesDir, "series:" + entry.SeriesIdentity);
            else if (!string.IsNullOrEmpty(entry.SeriesDir))
                legacySeries.Add(entry.SeriesDir);
        }
        var next = 0;
        bool Overlaps(string a, string b) =>
            string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(b + sep, StringComparison.OrdinalIgnoreCase)
            || b.StartsWith(a + sep, StringComparison.OrdinalIgnoreCase);

        async Task<WorkReservation?> TakeAsync(int slot)
        {
            while (true)
            {
                pool.Token.ThrowIfCancellationRequested();
                lock (registryLock)
                {
                    MediaItemInfo? item = null;
                    if (next < validItems.Count) item = validItems[next++];
                    else if (incoming != null) incoming.TryRead(out item);
                    if (item != null)
                    {
                        var key = $"{item.Provider}:{item.ItemId}";
                        const string newsFolder = "Nyheder og debat";
                        previous.TryGetValue(key, out var old);
                        var news = item.IsNews ?? (old?.ItemDir.StartsWith(newsFolder + "/", StringComparison.OrdinalIgnoreCase) == true);
                        var episode = item.Kind == MediaItemKind.Episode && !string.IsNullOrWhiteSpace(item.SeriesTitle);
                        var kind = episode ? SeriesFolderName : MoviesFolderName;
                        var container = news
                            ? (separateMoviesAndSeriesFolders ? Path.Combine(newsFolder, kind) : newsFolder)
                            : (separateMoviesAndSeriesFolders ? kind : sourceFolder);
                        var path = Path.GetFullPath(Path.Combine(rootFull, container, episode ? SeriesFolder(item) : MovieFolder(item)));
                        // FIFO reservations for the same item or intersecting output trees.
                        // Series metadata/assets and every season share the same tree.
                        var blockers = reserved.Where(w => w.Key == key || Overlaps(w.Path, path)).Select(w => w.Done.Task).ToArray();
                        var waiting = new WorkReservation(item, key, path, episode, blockers);
                        reserved.Add(waiting);
                        return waiting;
                    }
                    if (incoming == null) return null;
                    onWriter?.Invoke("Venter på titler");
                }
                onExportWorker?.Invoke(slot, string.Empty, "Venter på titler");
                if (!await incoming.WaitToReadAsync(pool.Token).ConfigureAwait(false)) return null;
            }
        }

        var modified = false;
        async Task PersistStateAsync(CancellationToken token)
        {
            SharedWriter("Gemmer eksportregister");
            var stateJson = JsonSerializer.Serialize(current, new JsonSerializerOptions { WriteIndented = true });
            var temporaryState = statePath + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporaryState, stateJson, Utf8NoBom, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(temporaryState, statePath, overwrite: true);
            }
            finally { File.Delete(temporaryState); }
        }

        async Task ExportWorkerAsync(int slot)
        {
            if (exportWorkerCount > 1) await Task.Yield(); // Start all parallel slots before draining an initial list.
            try
            {
                while (await TakeAsync(slot).ConfigureAwait(false) is { } work)
                {
                    var item = work.Item;
                    void Writer(string activity)
                    {
                        onExportWorker?.Invoke(slot, item.Title, activity);
                        lock (registryLock) onWriter?.Invoke(activity);
                    }
                    try
                    {
                        if (work.Blockers.Length != 0)
                        {
                            onExportWorker?.Invoke(slot, item.Title, "Venter på en overlappende mappe");
                            await Task.WhenAll(work.Blockers).WaitAsync(pool.Token).ConfigureAwait(false);
                        }
                        // A worker waiting for data or a path is not a running unit.
                        onExportWorker?.Invoke(slot, item.Title, "Venter på arbejdsadgang");
                        using var unit = await SyncRunControl.EnterAsync(control, pool.Token).ConfigureAwait(false);
                        onExportWorker?.Invoke(slot, item.Title, "Starter eksport");
                        var suffix = ToRelativeUnixPath(rootFull, work.Path);
                        var seriesWritable = true;
                        // Older registries do not have a series identity. Inspect only the
                        // existing own NFO for this reserved tree, outside the registry lock.
                        bool inspectLegacy;
                        lock (registryLock)
                            inspectLegacy = work.Episode && legacySeries.Contains(suffix) && !directories.ContainsKey(suffix)
                                && !unverifiedSeries.Contains(suffix);
                        var legacyIdentity = inspectLegacy ? ReadLegacySeriesIdentity(rootFull, rootPrefix, suffix) : null;
                        lock (registryLock)
                        {
                            if (inspectLegacy)
                            {
                                if (legacyIdentity == null) unverifiedSeries.Add(suffix);
                                else directories.TryAdd(suffix, "series:" + legacyIdentity);
                            }
                            var baseName = work.Episode ? EpisodeBaseName(item) : MovieBaseName(item);
                            var folderOwner = work.Episode ? "series:" + SeriesIdentity(item) : work.Key;
                            var fileKey = (work.Episode ? suffix + "/" + SeasonFolder(item) : suffix) + "/" + baseName;
                            // Sanitizing/truncating source names can alias two different items.
                            // Refuse to overwrite either one's media or shared artwork/NFO.
                            if ((directories.TryGetValue(suffix, out var owner) && owner != folderOwner) ||
                                (!work.Episode && legacySeries.Contains(suffix)) ||
                                (files.TryGetValue(fileKey, out var fileOwner) && fileOwner != work.Key))
                                throw new IOException("To forskellige titler har samme eksportsti. Eksisterende filer er bevaret.");
                            seriesWritable = !work.Episode || !unverifiedSeries.Contains(suffix);
                            if (seriesWritable) directories[suffix] = folderOwner;
                            files[fileKey] = work.Key;
                            onProgress?.Invoke(exportedCount, validItems.Count, item.Title, summary.AddedCount, summary.RemovedCount);
                        }
                        if (!string.Equals(item.Provider, "drtv", StringComparison.Ordinal))
                            throw new InvalidOperationException("Kun DR TV kan eksporteres.");
                        var streamTarget = item.Height > 0 && cleanBaseUrl.Length > 0
                            ? $"{cleanBaseUrl}/TinyOnlineSource/Best/{Uri.EscapeDataString(item.Provider)}/{Uri.EscapeDataString(item.ItemId)}/master.m3u8"
                            : item.UseRedirectEndpoint
                            ? $"{cleanBaseUrl}/TinyOnlineSource/Play/{Uri.EscapeDataString(item.Provider)}/{Uri.EscapeDataString(item.ItemId)}"
                            : item.DirectStreamUrl;
                        if (string.IsNullOrWhiteSpace(streamTarget))
                            throw new IOException($"Ingen streamadresse for {item.ItemId}.");

                        var entry = work.Episode
                            ? await ExportEpisodeAsync(rootFull, rootPrefix, work.Path, source.Name, item, streamTarget,
                                writtenSeries, writtenSeasons, seriesWritable, http, pool.Token, Writer).ConfigureAwait(false)
                            : await ExportMovieAsync(rootFull, rootPrefix, work.Path, source.Name, item, streamTarget,
                                http, pool.Token, Writer).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(entry.ItemDir))
                            throw new IOException($"Kunne ikke eksportere {item.ItemId} til biblioteket.");

                        lock (registryLock)
                        {
                            if (!current.TryGetValue(work.Key, out var old)) summary.AddedCount++;
                            else if (EntryPath(old) != EntryPath(entry))
                                current["retired:" + EntryPath(old)] = old;

                            activeKeysThisRun.Add(work.Key);
                            current[work.Key] = entry;
                            modified = true;
                            exportedCount++;
                            onProgress?.Invoke(exportedCount, validItems.Count, item.Title, summary.AddedCount, summary.RemovedCount);
                        }
                    }
                    catch
                    {
                        // Cancel sibling admissions before handing this path to a waiter.
                        await pool.CancelAsync().ConfigureAwait(false);
                        throw;
                    }
                    finally
                    {
                        lock (registryLock) reserved.Remove(work);
                        work.Done.TrySetResult();
                    }
                }
            }
            catch
            {
                await pool.CancelAsync().ConfigureAwait(false);
                throw;
            }
            finally { onExportWorker?.Invoke(slot, string.Empty, string.Empty); }
        }

        try
        {
            var workers = Enumerable.Range(0, Math.Clamp(exportWorkerCount, 1, 8))
                .Select(ExportWorkerAsync).ToArray();
            await Task.WhenAll(workers).ConfigureAwait(false);

            if (removeInvalid)
            {
                // In an incomplete inventory, only remove explicitly confirmed unavailable
                // DR entries, never unseen titles. Protect shared paths and all active keys.
                var confirmed = (confirmedUnavailableKeys ?? Enumerable.Empty<string>())
                    .Where(k => k.StartsWith("drtv:", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
                var toRemove = current.Keys.Where(k => !activeKeysThisRun.Contains(k)
                    && (!preserveUnseenPrevious || confirmed.Contains(k))).ToHashSet(StringComparer.Ordinal);
                var retained = current.Where(pair => !toRemove.Contains(pair.Key))
                    .Select(pair => EntryPath(pair.Value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var remKey in toRemove)
                {
                    using var unit = await SyncRunControl.EnterAsync(control, cancellationToken).ConfigureAwait(false);
                    var path = EntryPath(current[remKey]);
                    if (!otherPaths.Contains(path) && !retained.Contains(path))
                    {
                        SharedWriter("Rydder udløbet eksport op");
                        if (DeleteExportedEntry(rootFull, rootPrefix, current[remKey]) && !remKey.StartsWith("retired:", StringComparison.Ordinal))
                            summary.RemovedCount++;
                    }

                    current.Remove(remKey);
                    modified = true;
                    onProgress?.Invoke(exportedCount, validItems.Count, "Rydder udløbne titler op", summary.AddedCount, summary.RemovedCount);
                }
            }

            using var stateUnit = await SyncRunControl.EnterAsync(control, cancellationToken).ConfigureAwait(false);
            await PersistStateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (modified)
        {
            // Persist only completed writes/removals already performed. The sync
            // cursor still points to the last fully committed batch.
            await PersistStateAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        summary.ValidCount = exportedCount;
        return summary;
    }

    private sealed record WorkReservation(MediaItemInfo Item, string Key, string Path, bool Episode, Task[] Blockers)
    {
        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static string MovieFolder(MediaItemInfo item)
    {
        var safeId = SanitizeName(item.ItemId, "id", 48);
        var title = item.Year.HasValue ? $"{item.Title} ({item.Year.Value})" : item.Title;
        return $"{SanitizeName(title, safeId, 60)} [{safeId}]";
    }

    private static string SeriesFolder(MediaItemInfo item)
    {
        var safeSeriesId = SanitizeName(SeriesIdentity(item), "serie", 48);
        var title = item.SeriesYear.HasValue ? $"{item.SeriesTitle} ({item.SeriesYear.Value})" : item.SeriesTitle;
        return $"{SanitizeName(title, safeSeriesId, 55)} [{safeSeriesId}]";
    }

    private static string? ReadLegacySeriesIdentity(string root, string prefix, string relative)
    {
        try
        {
            var directory = ResolveSafePath(root, prefix, relative, minDepth: 2);
            if (directory == null) return null;
            var file = new FileInfo(Path.Combine(directory, "tvshow.nfo"));
            if (!file.Exists || file.Length > 1_000_000 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            return XElement.Load(file.FullName).Elements("uniqueid")
                .Where(id => (string?)id.Attribute("type") == "tinyonlinesource")
                .Select(id => id.Value)
                .FirstOrDefault(id => id.StartsWith("drtv:", StringComparison.Ordinal) && id.Length > 5)?[5..];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        { return null; }
    }

    private static string SeriesIdentity(MediaItemInfo item) =>
        string.IsNullOrWhiteSpace(item.SeriesId) ? item.SeriesTitle : item.SeriesId;

    private static string MovieBaseName(MediaItemInfo item) =>
        SanitizeName(item.Title, SanitizeName(item.ItemId, "id", 48), 80);

    private static int SeasonNumber(MediaItemInfo item) => Math.Max(0, item.SeasonNumber ?? 1);
    private static string SeasonFolder(MediaItemInfo item) => $"Season {SeasonNumber(item):D2}";

    private static string EpisodeBaseName(MediaItemInfo item)
    {
        var safeEpId = SanitizeName(item.ItemId, "ep", 40);
        var shortSeries = SanitizeName(item.SeriesTitle, "Serie", 35);
        var shortEpTitle = SanitizeName(string.IsNullOrWhiteSpace(item.EpisodeTitle) ? item.Title : item.EpisodeTitle, safeEpId, 40);
        var seasonNum = SeasonNumber(item);
        return item.EpisodeNumber.HasValue && item.EpisodeNumber.Value > 0
            ? $"{shortSeries} - S{seasonNum:D2}E{item.EpisodeNumber.Value:D2} - {shortEpTitle} [{safeEpId}]"
            : $"{shortSeries} - S{seasonNum:D2} - {shortEpTitle} [{safeEpId}]";
    }

    private sealed class WriterScope(Action<string> notify) : IDisposable
    {
        public void Dispose() => notify(string.Empty);
    }

    private static async Task<ExportedEntry> ExportMovieAsync(
        string rootFull,
        string rootPrefix,
        string itemDir,
        string sourceName,
        MediaItemInfo item,
        string streamTarget,
        HttpClient http,
        CancellationToken cancellationToken,
        Action<string>? onWriter)
    {
        if (!itemDir.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new ExportedEntry();
        }

        Directory.CreateDirectory(itemDir);

        var baseName = MovieBaseName(item);
        onWriter?.Invoke("Skriver afspilningslink (.strm)");
        await WriteAtomicTextAsync(Path.Combine(itemDir, $"{baseName}.strm"), streamTarget, cancellationToken).ConfigureAwait(false);
        WriteMovieNfo(Path.Combine(itemDir, $"{baseName}.nfo"), sourceName, item, onWriter: onWriter);

        await LogoAsync(itemDir,item.Metadata,http,cancellationToken,onWriter).ConfigureAwait(false);
        if (Options.DownloadCovers && !string.IsNullOrWhiteSpace(item.CoverUrl))
        {
            await TryDownloadAsync(item.CoverUrl, Path.Combine(itemDir, "poster.jpg"), http, expectWebVtt: false, cancellationToken, onWriter, "coverbillede").ConfigureAwait(false);
        }

        if (Options.DownloadBackgrounds && !string.IsNullOrWhiteSpace(item.BackdropUrl) &&
            !string.Equals(item.BackdropUrl, item.CoverUrl, StringComparison.OrdinalIgnoreCase))
        {
            await TryDownloadAsync(item.BackdropUrl, Path.Combine(itemDir, "fanart.jpg"), http, expectWebVtt: false, cancellationToken, onWriter, "baggrundsbillede").ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(item.SubtitleUrl))
        {
            var lang = string.IsNullOrWhiteSpace(item.SubtitleLanguage) ? "da" : item.SubtitleLanguage;
            await TryDownloadAsync(item.SubtitleUrl, Path.Combine(itemDir, $"{baseName}.{lang}.vtt"), http, expectWebVtt: true, cancellationToken, onWriter, "undertekster").ConfigureAwait(false);
        }

        return new ExportedEntry
        {
            Kind = "Movie",
            ItemDir = ToRelativeUnixPath(rootFull, itemDir),
            FileBase = baseName,
        };
    }

    private static async Task<ExportedEntry> ExportEpisodeAsync(
        string rootFull,
        string rootPrefix,
        string seriesDir,
        string sourceName,
        MediaItemInfo item,
        string streamTarget,
        System.Collections.Concurrent.ConcurrentDictionary<string, byte> writtenSeries,
        System.Collections.Concurrent.ConcurrentDictionary<string, byte> writtenSeasons,
        bool seriesWritable,
        HttpClient http,
        CancellationToken cancellationToken,
        Action<string>? onWriter)
    {
        var seasonNum = SeasonNumber(item);
        var seasonFolderName = SeasonFolder(item);

        var seasonDir = Path.GetFullPath(Path.Combine(seriesDir, seasonFolderName));
        if (!seriesDir.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ||
            !seasonDir.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new ExportedEntry();
        }

        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(seasonDir);

        if (seriesWritable && writtenSeries.TryAdd(seriesDir, 0))
        {
            WriteTvShowNfo(Path.Combine(seriesDir, "tvshow.nfo"), sourceName, item, onWriter: onWriter);
            await LogoAsync(seriesDir,item.ShowMetadata,http,cancellationToken,onWriter).ConfigureAwait(false);
            if (Options.DownloadCovers && !string.IsNullOrWhiteSpace(item.SeriesCoverUrl))
            {
                await TryDownloadAsync(item.SeriesCoverUrl, Path.Combine(seriesDir, "poster.jpg"), http, expectWebVtt: false, cancellationToken, onWriter, "seriens coverbillede").ConfigureAwait(false);
            }

            if (Options.DownloadBackgrounds && !string.IsNullOrWhiteSpace(item.SeriesBackdropUrl) &&
                !string.Equals(item.SeriesBackdropUrl, item.SeriesCoverUrl, StringComparison.OrdinalIgnoreCase))
            {
                await TryDownloadAsync(item.SeriesBackdropUrl, Path.Combine(seriesDir, "fanart.jpg"), http, expectWebVtt: false, cancellationToken, onWriter, "seriens baggrundsbillede").ConfigureAwait(false);
            }
        }

        if (seriesWritable && writtenSeasons.TryAdd(seasonDir, 0))
        {
            WriteSeasonNfo(Path.Combine(seasonDir, "season.nfo"), seasonNum, onWriter: onWriter);
        }

        var epTitleClean = string.IsNullOrWhiteSpace(item.EpisodeTitle) ? item.Title : item.EpisodeTitle;
        var baseName = EpisodeBaseName(item);

        onWriter?.Invoke("Skriver afspilningslink (.strm)");
        await WriteAtomicTextAsync(Path.Combine(seasonDir, $"{baseName}.strm"), streamTarget, cancellationToken).ConfigureAwait(false);
        WriteEpisodeNfo(Path.Combine(seasonDir, $"{baseName}.nfo"), sourceName, item, seasonNum, epTitleClean, onWriter: onWriter);

        var thumbUrl = !string.IsNullOrWhiteSpace(item.BackdropUrl) ? item.BackdropUrl : item.CoverUrl;
        if (Options.DownloadExtras && !string.IsNullOrWhiteSpace(thumbUrl))
        {
            await TryDownloadAsync(thumbUrl, Path.Combine(seasonDir, $"{baseName}-thumb.jpg"), http, expectWebVtt: false, cancellationToken, onWriter, "afsnitsbillede").ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(item.SubtitleUrl))
        {
            var lang = string.IsNullOrWhiteSpace(item.SubtitleLanguage) ? "da" : item.SubtitleLanguage;
            await TryDownloadAsync(item.SubtitleUrl, Path.Combine(seasonDir, $"{baseName}.{lang}.vtt"), http, expectWebVtt: true, cancellationToken, onWriter, "undertekster").ConfigureAwait(false);
        }

        return new ExportedEntry
        {
            Kind = "Episode",
            ItemDir = ToRelativeUnixPath(rootFull, seasonDir),
            FileBase = baseName,
            SeriesDir = ToRelativeUnixPath(rootFull, seriesDir),
            SeasonDir = ToRelativeUnixPath(rootFull, seasonDir),
            SeriesIdentity = seriesWritable ? SeriesIdentity(item) : "",
        };
    }

    private static bool DeleteExportedEntry(string rootFull, string rootPrefix, ExportedEntry entry)
    {
        var deletedAny = false;
        var itemFull = ResolveSafePath(rootFull, rootPrefix, entry.ItemDir, minDepth: 2);
        if (itemFull == null)
        {
            return false;
        }

        if (string.Equals(entry.Kind, "Episode", StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(itemFull) && !string.IsNullOrWhiteSpace(entry.FileBase) && Path.GetFileName(entry.FileBase) == entry.FileBase)
            {
                var safeBase = entry.FileBase;
                foreach (var ext in new[] { ".strm", ".nfo", "-thumb.jpg" })
                {
                    var path = Path.Combine(itemFull, safeBase + ext);
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        deletedAny = true;
                    }
                }

                try
                {
                    foreach (var vtt in Directory.EnumerateFiles(itemFull, $"{safeBase}.*.vtt"))
                    {
                        File.Delete(vtt);
                        deletedAny = true;
                    }
                }
                catch
                {
                    // Ignorér oprydningsfejl på enkelte undertekster
                }
            }

            CleanupEmptySeasonAndSeries(rootFull, rootPrefix, entry.SeasonDir, entry.SeriesDir);
            return deletedAny;
        }

        if (Directory.Exists(itemFull))
        {
            // Only remove plugin-generated files; never recursively delete user media.
            if (string.IsNullOrWhiteSpace(entry.FileBase) || Path.GetFileName(entry.FileBase) != entry.FileBase)
                return false;
            foreach (var name in new[] { entry.FileBase + ".strm", entry.FileBase + ".nfo", "poster.jpg", "fanart.jpg" })
            {
                var file = Path.Combine(itemFull, name);
                if (File.Exists(file)) { File.Delete(file); deletedAny = true; }
            }
            foreach (var file in Directory.EnumerateFiles(itemFull, entry.FileBase + ".*.vtt"))
            {
                File.Delete(file);
                deletedAny = true;
            }
            if (!Directory.EnumerateFileSystemEntries(itemFull).Any()) Directory.Delete(itemFull);
            return deletedAny;
        }

        return false;
    }

    private static void CleanupEmptySeasonAndSeries(string rootFull, string rootPrefix, string seasonRel, string seriesRel)
    {
        var seasonFull = ResolveSafePath(rootFull, rootPrefix, seasonRel, minDepth: 3);
        if (seasonFull != null && Directory.Exists(seasonFull))
        {
            if (!Directory.EnumerateFiles(seasonFull, "*.strm", SearchOption.AllDirectories).Any())
            {
                RemoveKnownMetadataAndEmptyDirectory(seasonFull, new[] { "season.nfo" });
            }
        }

        var seriesFull = ResolveSafePath(rootFull, rootPrefix, seriesRel, minDepth: 2);
        if (seriesFull != null && Directory.Exists(seriesFull))
        {
            if (!Directory.EnumerateFiles(seriesFull, "*.strm", SearchOption.AllDirectories).Any())
            {
                RemoveKnownMetadataAndEmptyDirectory(seriesFull, new[] { "tvshow.nfo", "poster.jpg", "fanart.jpg" });
            }
        }
    }

    private static void RemoveKnownMetadataAndEmptyDirectory(string directory, string[] knownNames)
    {
        if (Directory.EnumerateFileSystemEntries(directory).Any(p => !knownNames.Contains(Path.GetFileName(p), StringComparer.Ordinal))) return;
        foreach (var name in knownNames)
        {
            var path = Path.Combine(directory, name);
            if (File.Exists(path)) File.Delete(path);
        }
        if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }

    private static string? ResolveSafePath(string rootFull, string rootPrefix, string relativeUnixPath, int minDepth)
    {
        if (string.IsNullOrWhiteSpace(relativeUnixPath))
        {
            return null;
        }

        var parts = relativeUnixPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < minDepth || parts.Any(p => p is "." or ".."))
        {
            return null;
        }

        var combined = Path.GetFullPath(Path.Combine(rootFull, relativeUnixPath.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(rootPrefix, comparison)) return null;
        // Refuse to follow directory symlinks/junctions during cleanup.
        var current = combined;
        while (!string.Equals(current, rootFull, comparison))
        {
            if (Directory.Exists(current) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return null;
            var parent = Path.GetDirectoryName(current);
            if (parent == null || parent == current) return null;
            current = parent;
        }
        return combined;
    }

    private static string ToRelativeUnixPath(string rootFull, string fullPath) =>
        Path.GetRelativePath(rootFull, fullPath).Replace('\\', '/');

    private static PluginConfiguration Options => Plugin.Instance?.Configuration ?? new();
    private static void SaveNfo(string path, XDocument doc, SourceMetadata? meta, bool missingOnly = false, Action<string>? onWriter = null)
    {
        var root = doc.Root!;
        var cfg = Options;
        if (File.Exists(path) && !cfg.UpdateNfo && !missingOnly) return;
        if (meta != null && cfg.ExtendedMetadata)
        {
            foreach (var (tag, values) in meta.Fields)
            {
                if (!cfg.IncludePeople && tag is ("director" or "credits" or "producer")) continue;
                foreach (var value in values)
                {
                    root.Add(new XElement(tag, value));
                    if (tag == "premiered" && root.Name == "episodedetails") root.Add(new XElement("aired",value));
                }
            }
            if (cfg.IncludePeople)
                foreach (var (name, role) in meta.Actors)
                    root.Add(new XElement("actor", new XElement("name", name), role == "" ? null : new XElement("role",role)));
        }
        root.Elements().Where(e => string.IsNullOrWhiteSpace(e.Value)).Remove();
        if (File.Exists(path))
        {
            XElement old;
            try { old = XElement.Load(path); }
            catch (System.Xml.XmlException) { return; }
            if (old.Name != root.Name || string.Equals(old.Element("lockdata")?.Value,"true",StringComparison.OrdinalIgnoreCase)) return;
            foreach (var group in old.Elements().GroupBy(e => e.Name))
            {
                if (group.Key == "uniqueid")
                {
                    foreach (var id in group.Where(e => (string?)e.Attribute("type") != "tinyonlinesource")) root.Add(new XElement(id));
                    continue;
                }
                if (missingOnly && group.Any(e => !string.IsNullOrWhiteSpace(e.Value)))
                    root.Elements(group.Key).Remove();
                if (!root.Elements(group.Key).Any() && (missingOnly || cfg.PreserveFields || group.Key.LocalName is "playcount" or "resume" or "watched" or "lastplayed" or "lockdata"))
                    root.Add(group.Select(e => new XElement(e)));
            }
        }
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var detail = root.Element("plot") != null ? "titel og beskrivelse" : "titel og metadata";
            onWriter?.Invoke(root.Name.LocalName switch
            {
                "tvshow" => $"Skriver seriemetadata (.nfo): {detail}",
                "season" => "Skriver sæsonmetadata (.nfo)",
                "episodedetails" => $"Skriver afsnitsmetadata (.nfo): {detail}",
                _ => $"Skriver filmmetadata (.nfo): {detail}",
            });
            doc.Save(tmp);
            File.Move(tmp,path,true);
        }
        finally { File.Delete(tmp); }
    }

    private static async Task LogoAsync(string directory, SourceMetadata metadata, HttpClient http, CancellationToken token, Action<string>? onWriter)
    {
        if (Options.DownloadExtras && new DrtvAdapter().IsAllowedStreamHost(metadata.Logo) &&
            Uri.TryCreate(metadata.Logo, UriKind.Absolute, out var uri) && uri.AbsolutePath.EndsWith(".png",StringComparison.OrdinalIgnoreCase))
            await TryDownloadAsync(metadata.Logo, Path.Combine(directory,"logo.png"),http,false,token,onWriter,"logo").ConfigureAwait(false);
    }

    private static void WriteMovieNfo(string nfoPath, string sourceName, MediaItemInfo item, bool missingOnly = false, Action<string>? onWriter = null)
    {
        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(
                "movie",
                new XElement("title", item.Title),
                new XElement("plot", item.Description),
                item.Year.HasValue ? new XElement("year", item.Year.Value) : null,
                new XElement("studio", sourceName),
                new XElement(
                    "uniqueid",
                    new XAttribute("type", "tinyonlinesource"),
                    new XAttribute("default", "true"),
                    $"{item.Provider}:{item.ItemId}")));

        SaveNfo(nfoPath, doc, item.Metadata, missingOnly, onWriter);
    }

    private static void WriteTvShowNfo(string nfoPath, string sourceName, MediaItemInfo item, bool missingOnly = false, Action<string>? onWriter = null)
    {
        var seriesId = string.IsNullOrWhiteSpace(item.SeriesId) ? item.SeriesTitle : item.SeriesId;
        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(
                "tvshow",
                new XElement("title", item.SeriesTitle),
                new XElement("plot", item.SeriesDescription),
                item.SeriesYear.HasValue ? new XElement("year", item.SeriesYear.Value) : null,
                new XElement("studio", sourceName),
                new XElement(
                    "uniqueid",
                    new XAttribute("type", "tinyonlinesource"),
                    new XAttribute("default", "true"),
                    $"{item.Provider}:{seriesId}")));

        SaveNfo(nfoPath, doc, item.ShowMetadata, missingOnly, onWriter);
    }

    private static void WriteSeasonNfo(string nfoPath, int seasonNumber, bool missingOnly = false, Action<string>? onWriter = null)
    {
        var title = seasonNumber == 0 ? "Ekstra" : $"Sæson {seasonNumber}";
        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(
                "season",
                new XElement("seasonnumber", seasonNumber),
                new XElement("title", title)));

        SaveNfo(nfoPath, doc, null, missingOnly, onWriter);
    }

    private static void WriteEpisodeNfo(string nfoPath, string sourceName, MediaItemInfo item, int seasonNumber, string episodeTitle, bool missingOnly = false, Action<string>? onWriter = null)
    {
        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(
                "episodedetails",
                new XElement("title", episodeTitle),
                new XElement("showtitle", item.SeriesTitle),
                new XElement("season", seasonNumber),
                item.EpisodeNumber.HasValue && item.EpisodeNumber.Value > 0 ? new XElement("episode", item.EpisodeNumber.Value) : null,
                new XElement("plot", item.Description),
                item.Year.HasValue ? new XElement("year", item.Year.Value) : null,
                new XElement("studio", sourceName),
                new XElement(
                    "uniqueid",
                    new XAttribute("type", "tinyonlinesource"),
                    new XAttribute("default", "true"),
                    $"{item.Provider}:{item.ItemId}")));

        SaveNfo(nfoPath, doc, item.Metadata, missingOnly, onWriter);
    }

    internal static async Task WriteAtomicTextAsync(string path, string value, CancellationToken token) =>
        await WriteAtomicBytesAsync(path, Utf8NoBom.GetBytes(value), token).ConfigureAwait(false);

    internal static async Task WriteAtomicBytesAsync(string path, byte[] bytes, CancellationToken token)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static async Task TryDownloadAsync(string url, string destinationPath, HttpClient http, bool expectWebVtt, CancellationToken cancellationToken, Action<string>? onWriter, string asset)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            onWriter?.Invoke($"Henter {asset}");
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return;
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > 15_000_000)
            {
                return;
            }

            if (expectWebVtt)
            {
                var head = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 32)).TrimStart('\uFEFF', ' ', '\r', '\n');
                if (!head.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            onWriter?.Invoke($"Gemmer {asset}");
            await WriteAtomicBytesAsync(destinationPath, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            // Cover/undertekster er valgfri berigelse; fejler ikke hele stream-eksporten
        }
    }

    private static Dictionary<string, ExportedEntry> LoadState(string statePath)
    {
        if (!File.Exists(statePath))
        {
            return new Dictionary<string, ExportedEntry>(StringComparer.Ordinal);
        }

        try
        {
            var raw = File.ReadAllText(statePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<Dictionary<string, ExportedEntry>>(raw)
                   ?? new Dictionary<string, ExportedEntry>(StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            throw new IOException($"Kunne ikke læse bibliotekets statusfil {statePath}. Ingen oprydning udføres.", ex);
        }
    }

    private static string EntryPath(ExportedEntry entry) => entry.ItemDir + "/" + entry.FileBase;

    private static HashSet<string> LoadOtherSourcePaths(string stateDir, string currentStatePath)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(stateDir))
        {
            return keys;
        }

        var currentFull = Path.GetFullPath(currentStatePath);
        foreach (var file in Directory.EnumerateFiles(stateDir, "*.json"))
        {
            if (string.Equals(Path.GetFullPath(file), currentFull, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var entry in LoadState(file).Values)
            {
                keys.Add(EntryPath(entry));
            }
        }

        return keys;
    }

    public static string SanitizeName(string raw, string fallback, int maxLength = 100)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var invalid = Path.GetInvalidFileNameChars().Concat(ExtraInvalidChars).Distinct().ToArray();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return fallback;
        }

        return cleaned.Length > maxLength ? cleaned.Substring(0, maxLength).TrimEnd().TrimEnd('.') : cleaned;
    }
}
