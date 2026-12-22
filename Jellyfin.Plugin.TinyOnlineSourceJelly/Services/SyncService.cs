using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

public class SyncResultDto
{
    public bool Success { get; set; }

    public bool Started { get; set; }

    public string Message { get; set; } = string.Empty;

    public int TotalAdded { get; set; }

    public int TotalRemoved { get; set; }

    public int TotalValid { get; set; }
}

public class SyncProgressSnapshot
{
    public string[] Workers { get; set; } = Array.Empty<string>();
    public int QueuedFiles { get; set; }
    public string Quality { get; set; } = "";
    public bool IsRunning { get; set; }

    public bool HasCompleted { get; set; }

    public bool Success { get; set; } = true;

    public bool PartialSyncScheduled { get; set; }

    public string NextPartialSyncUtc { get; set; } = string.Empty;

    public string CurrentSourceName { get; set; } = string.Empty;

    public string Phase { get; set; } = string.Empty;

    public int CurrentSourceIndex { get; set; }

    public int TotalSources { get; set; }

    public int CatalogFound { get; set; }
    public int CatalogProcessed { get; set; }
    public bool HasCatalogCounts { get; set; }
    public int CatalogFailed { get; set; }
    public int CatalogFiltered { get; set; }
    public int CatalogUnclassified { get; set; }
    public int CatalogValid { get; set; }
    public bool CatalogTotalKnown { get; set; }
    public bool IsExporting { get; set; }
    public int ExportedItems { get; set; }
    public int ExportTotal { get; set; }
    public double? LibraryScanPercent { get; set; }

    public int CurrentItemIndex { get; set; }

    public int TotalItems { get; set; }

    public string CurrentItemTitle { get; set; } = string.Empty;

    public int TotalValid { get; set; }

    public int TotalAdded { get; set; }

    public int TotalRemoved { get; set; }

    public int TotalInvalid { get; set; }

    public string Message { get; set; } = string.Empty;

    public string StartedUtc { get; set; } = string.Empty;

    public string FinishedUtc { get; set; } = string.Empty;

    public List<string> RecentErrors { get; set; } = new List<string>();
}

public static partial class SyncService
{
    private static readonly SemaphoreSlim SyncLock = new SemaphoreSlim(1, 1);
    private static readonly object ProgressLock = new object();
    private static readonly object TimerLock = new object();

    private static SyncProgressSnapshot CurrentProgress = new SyncProgressSnapshot();
    private static Timer? PartialRetryTimer;
    private static DateTime? ScheduledPartialUtc;
    private static string? ScheduledSourceId;
    private static ILogger? LastLogger;
    private static ILibraryManager? LastLibraryManager;

    private static readonly HttpClient SharedHttp = new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(25),
    };

    private static readonly IWebKildeAdapter[] Adapters = new IWebKildeAdapter[]
    {
        new StreamImdbAdapter(),
        new DrtvAdapter(),
    };

    private static Timer? intervalTimer;
    private static DateTime retryAfterUtc;

    public static void StartIntervalTimer(ILibraryManager manager, ILogger logger)
    {
        lock (TimerLock)
        {
            intervalTimer ??= new Timer(async _ =>
            {
                try
                {
                    var config = Plugin.Instance?.Configuration;
                    if (config == null || config.CatalogIntervalHours <= 0 || DateTime.UtcNow < retryAfterUtc ||
                        (!config.Sources.Any(x => x.Enabled) && !File.Exists(Plugin.Instance!.MovieIndexPath)) || GetProgress().IsRunning) return;
                    lock (TimerLock) { if (ScheduledPartialUtc.HasValue) return; }
                    if (!DateTimeOffset.TryParse(config.LastFullUtc, out var last) ||
                        last.AddHours(Math.Clamp(config.CatalogIntervalHours, 1, 8760)) > DateTimeOffset.UtcNow) return;
                    retryAfterUtc = DateTime.UtcNow.AddMinutes(15);
                    await RunSyncAsync(null, manager, logger, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) { logger.LogError(ex, "Fejl under planlagt katalogscan"); }
            }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        }
    }

    public static async Task<SyncResultDto> RemoveAsync(string id, bool cleanup, ILibraryManager manager, CancellationToken token)
    {
        if (!await SyncLock.WaitAsync(0, token).ConfigureAwait(false))
            return new() { Message = "Vent til synkroniseringen er afsluttet." };
        try
        {
            var plugin = Plugin.Instance!;
            var cfg = plugin.Configuration;
            var src = cfg.Sources.SingleOrDefault(x => x.Id == id);
            if (src == null) return new() { Message = "Ukendt kilde." };
            var removed = 0;
            if (cleanup)
            {
                if (string.IsNullOrWhiteSpace(cfg.OutputDirectory) || !Directory.Exists(cfg.OutputDirectory))
                    return new() { Message = "Biblioteksmappen er utilgængelig." };
                var summary = await LibraryExporter.SyncSourceAsync(cfg.OutputDirectory, cfg.ServerBaseUrl ?? "", src,
                    new(), cfg.SeparateMoviesAndSeriesFolders, true, false, SharedHttp, token).ConfigureAwait(false);
                removed = summary.RemovedCount;
            }
            cfg.Sources.Remove(src);
            plugin.SaveConfiguration();
            if (cleanup && cfg.TriggerLibraryScan && removed > 0) manager.QueueLibraryScan();
            return new() { Success = true, TotalRemoved = removed, Message = cleanup
                ? $"Kilde fjernet. {removed} titler ryddet." : "Kilde fjernet. Filer bevaret." };
        }
        finally { SyncLock.Release(); }
    }

    public static HttpClient Http => SharedHttp;

    public static IWebKildeAdapter? GetAdapterByKey(string providerKey) =>
        Adapters.FirstOrDefault(a => string.Equals(a.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase));

    public static IWebKildeAdapter? ResolveAdapter(SourceEntry source)
    {
        if (!string.IsNullOrWhiteSpace(source.Provider) &&
            !string.Equals(source.Provider, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return GetAdapterByKey(source.Provider);
        }

        return Adapters.FirstOrDefault(a => a.CanHandle(source.Url));
    }

    public static SyncProgressSnapshot GetProgress()
    {
        lock (ProgressLock)
        {
            DateTime? nextUtc;
            lock (TimerLock)
            {
                nextUtc = ScheduledPartialUtc;
            }

            var nextText = nextUtc.HasValue
                ? nextUtc.Value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'")
                : CurrentProgress.NextPartialSyncUtc;

            return new SyncProgressSnapshot
            {
                Workers = CurrentProgress.Workers.ToArray(),
                QueuedFiles = CurrentProgress.QueuedFiles,
                Quality = CurrentProgress.Quality,
                IsRunning = CurrentProgress.IsRunning,
                HasCompleted = CurrentProgress.HasCompleted,
                Success = CurrentProgress.Success,
                PartialSyncScheduled = nextUtc.HasValue || CurrentProgress.PartialSyncScheduled,
                NextPartialSyncUtc = nextText,
                CurrentSourceName = CurrentProgress.CurrentSourceName,
                Phase = CurrentProgress.Phase,
                CurrentSourceIndex = CurrentProgress.CurrentSourceIndex,
                TotalSources = CurrentProgress.TotalSources,
                CatalogFound = CurrentProgress.CatalogFound,
                CatalogProcessed = CurrentProgress.CatalogProcessed,
                HasCatalogCounts = CurrentProgress.HasCatalogCounts,
                CatalogFailed = CurrentProgress.CatalogFailed,
                CatalogFiltered = CurrentProgress.CatalogFiltered,
                CatalogUnclassified = CurrentProgress.CatalogUnclassified,
                CatalogValid = CurrentProgress.CatalogValid,
                CatalogTotalKnown = CurrentProgress.CatalogTotalKnown,
                IsExporting = CurrentProgress.IsExporting,
                ExportedItems = CurrentProgress.ExportedItems,
                ExportTotal = CurrentProgress.ExportTotal,
                LibraryScanPercent = CurrentProgress.LibraryScanPercent,
                CurrentItemIndex = CurrentProgress.CurrentItemIndex,
                TotalItems = CurrentProgress.TotalItems,
                CurrentItemTitle = CurrentProgress.CurrentItemTitle,
                TotalValid = CurrentProgress.TotalValid,
                TotalAdded = CurrentProgress.TotalAdded,
                TotalRemoved = CurrentProgress.TotalRemoved,
                TotalInvalid = CurrentProgress.TotalInvalid,
                Message = CurrentProgress.Message,
                StartedUtc = CurrentProgress.StartedUtc,
                FinishedUtc = CurrentProgress.FinishedUtc,
                RecentErrors = new List<string>(CurrentProgress.RecentErrors),
            };
        }
    }

    private static void UpdateProgress(Action<SyncProgressSnapshot> updater)
    {
        lock (ProgressLock)
        {
            updater(CurrentProgress);
        }
    }

    private static void AddRecentError(string error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return;
        }

        lock (ProgressLock)
        {
            CurrentProgress.RecentErrors.Add(error);
            if (CurrentProgress.RecentErrors.Count > 20)
            {
                CurrentProgress.RecentErrors.RemoveAt(0);
            }
        }
    }

    private static void ClearScheduledPartialTimer()
    {
        lock (TimerLock)
        {
            PartialRetryTimer?.Dispose();
            PartialRetryTimer = null;
            ScheduledPartialUtc = null;
            ScheduledSourceId = null;
        }
    }

    private static void SchedulePartialSync(string? sourceId, TimeSpan delay, ILogger? logger)
    {
        var safeDelay = delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay;
        var runAtUtc = DateTime.UtcNow.Add(safeDelay);

        lock (TimerLock)
        {
            PartialRetryTimer?.Dispose();
            ScheduledPartialUtc = runAtUtc;
            ScheduledSourceId = sourceId;
            PartialRetryTimer = new Timer(
                async _ =>
                {
                    lock (TimerLock)
                    {
                        if (ScheduledPartialUtc != runAtUtc) return;
                        ClearScheduledPartialTimer();
                    }

                    try
                    {
                        var result = await RunSyncAsync(sourceId, LastLibraryManager, logger, CancellationToken.None).ConfigureAwait(false);
                        if (!result.Success && result.Message == "En synkronisering kører allerede.")
                            SchedulePartialSync(sourceId, TimeSpan.FromMinutes(1), logger);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(ex, "Automatisk fortsættelse fejlede");
                    }
                },
                null,
                safeDelay,
                Timeout.InfiniteTimeSpan);
        }
    }

    public static SyncResultDto StartSyncInBackground(
        string? onlySourceId,
        ILibraryManager? libraryManager,
        ILogger? logger)
    {
        // Reserve the same gate used by scheduled tasks before acknowledging a manual start.
        if (!SyncLock.Wait(0))
            return new SyncResultDto { Success = false, Started = false, Message = "En synkronisering kører allerede." };

        ResetProgress();
        ClearScheduledPartialTimer();
        _ = Task.Run(async () =>
        {
            try
            {
                await RunSyncInternalAsync(onlySourceId, libraryManager, logger, CancellationToken.None, lockAlreadyHeld: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Uventet fejl i baggrundssynkronisering for TinyOnlineSourceJelly");
            }
        });

        return new SyncResultDto { Success = true, Started = true, Message = "Synkronisering startet..." };
    }

    private static void ResetProgress()
    {
        lock (ProgressLock)
        {
            CurrentProgress = new SyncProgressSnapshot
            {
                IsRunning = true,
                Phase = "Starter synkronisering...",
                Message = "Synkronisering startet...",
                StartedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"),
            };
        }
    }

    public static Task<SyncResultDto> RunSyncAsync(
        string? onlySourceId,
        ILibraryManager? libraryManager,
        ILogger? logger,
        CancellationToken cancellationToken) =>
        RunSyncInternalAsync(onlySourceId, libraryManager, logger, cancellationToken);

    private static async Task<SyncResultDto> RunSyncInternalAsync(
        string? onlySourceId,
        ILibraryManager? libraryManager,
        ILogger? logger,
        CancellationToken cancellationToken,
        bool lockAlreadyHeld = false)
    {
        if (!lockAlreadyHeld)
        {
            if (!await SyncLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                return new SyncResultDto { Success = false, Message = "En synkronisering kører allerede." };
            ResetProgress();
        }
        try
        {
        if (libraryManager != null) LastLibraryManager = libraryManager;
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            UpdateProgress(p =>
            {
                p.IsRunning = false;
                p.HasCompleted = true;
                p.Success = false;
                p.Phase = "Fejl";
                p.Message = "Plugin er ikke initialiseret.";
                p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
            });
            return new SyncResultDto { Success = false, Message = "Plugin er ikke initialiseret." };
        }

            var config = plugin.Configuration;
            if (string.IsNullOrWhiteSpace(config.OutputDirectory))
            {
                const string msg = "Angiv først en biblioteksmappe i indstillingerne og tryk Gem.";
                UpdateProgress(p =>
                {
                    p.IsRunning = false;
                    p.HasCompleted = true;
                    p.Success = false;
                    p.Phase = "Fejl";
                    p.Message = msg;
                    p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
                });
                return new SyncResultDto { Success = false, Message = msg };
            }

            if (!config.UseDirectStreamUrls && string.IsNullOrWhiteSpace(config.ServerBaseUrl))
            {
                const string msg = "Angiv Jellyfin-serverens URL i indstillingerne, eller slå direkte HLS-URL til.";
                UpdateProgress(p =>
                {
                    p.IsRunning = false;
                    p.HasCompleted = true;
                    p.Success = false;
                    p.Phase = "Fejl";
                    p.Message = msg;
                    p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
                });
                return new SyncResultDto { Success = false, Message = msg };
            }

            var serverBaseUrl = (config.ServerBaseUrl ?? string.Empty).Trim().TrimEnd('/');

            var targets = string.IsNullOrWhiteSpace(onlySourceId)
                ? config.Sources.Where(s => s.Enabled).ToList()
                : onlySourceId == "__pending__"
                    ? config.Sources.Where(s => s.Enabled && !string.IsNullOrEmpty(s.SyncCycleKey)).ToList()
                    : config.Sources.Where(s => s.Enabled && string.Equals(s.Id, onlySourceId, StringComparison.OrdinalIgnoreCase)).ToList();

            var includeMovies = string.IsNullOrWhiteSpace(onlySourceId) && File.Exists(plugin.MovieIndexPath);
            if (targets.Count == 0 && !includeMovies)
            {
                const string msg = "Ingen aktive kilder at synkronisere.";
                UpdateProgress(p =>
                {
                    p.IsRunning = false;
                    p.HasCompleted = true;
                    p.Success = true;
                    p.Phase = "Færdig";
                    p.Message = msg;
                    p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
                });
                return new SyncResultDto { Success = true, Message = msg };
            }

            UpdateProgress(p =>
            {
                p.IsRunning = true;
                p.HasCompleted = false;
                p.Success = true;
                p.PartialSyncScheduled = false;
                p.NextPartialSyncUtc = string.Empty;
                p.TotalSources = targets.Count;
                p.CurrentSourceIndex = 0;
                p.TotalValid = 0;
                p.TotalAdded = 0;
                p.TotalRemoved = 0;
                p.TotalInvalid = 0;
                p.RecentErrors.Clear();
                if (string.IsNullOrWhiteSpace(p.StartedUtc))
                {
                    p.StartedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
                }
            });

            var result = new SyncResultDto { Success = true };
            var hadAbort = false;
            var changedStreams = false;
            var totalInvalidOverall = 0;
            TimeSpan? partialDelay = null;
            var partialSourceIds = new List<string>();

            var continuingBatch = false;
            for (var sIdx = 0; sIdx < targets.Count; sIdx++)
            {
                var source = targets[sIdx];
                var previousBatch = continuingBatch;
                continuingBatch = false;
                cancellationToken.ThrowIfCancellationRequested();
                source.LastSyncUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'");
                source.NextPartialSyncUtc = string.Empty;
                source.LastError = string.Empty;
                if (!previousBatch)
                {
                    source.AddedCount = source.RemovedCount = source.InvalidCount = 0;
                    if (string.IsNullOrEmpty(source.SyncCycleKey)) source.InvalidDetails = new List<string>();
                }

                UpdateProgress(p =>
                {
                    p.CurrentSourceIndex = sIdx + 1;
                    p.CurrentSourceName = source.Name;
                    p.CatalogFound = 0;
                    p.CatalogProcessed = 0;
                    p.HasCatalogCounts = true;
                    p.CatalogFailed = p.CatalogFiltered = p.CatalogUnclassified = 0;
                    p.CatalogValid = 0;
                    p.CatalogTotalKnown = false;
                    p.IsExporting = false;
                    p.ExportedItems = 0;
                    p.ExportTotal = 0;
                    p.LibraryScanPercent = null;
                    p.CurrentItemIndex = 0;
                    p.TotalItems = 0;
                    p.CurrentItemTitle = string.Empty;
                    p.Quality = source.LastQuality;
                    p.Phase = previousBatch && source.SyncCatalogJson.Length > 0 ? "Fortsætter fra gemt katalog" : "Henter katalog...";
                    p.Message = $"Kilde {sIdx + 1}/{targets.Count}: {source.Name} – {p.Phase}";
                });

                var adapter = ResolveAdapter(source);
                if (adapter == null)
                {
                    source.LastError = "Ingen kompatibel lovlig adapter fundet for dette link.";
                    AddRecentError($"{source.Name}: {source.LastError}");
                    hadAbort = true;
                    continue;
                }

                try
                {
                    ScrapeResult scraped;
                    ExportSummary? streamed = null;
                    if (adapter is IProgressAwareWebKildeAdapter progressAdapter)
                    {
                        var baseValid = result.TotalValid;
                        var baseInvalid = totalInvalidOverall;
                        UpdateProgress(p =>
                        {
                            p.Workers = Enumerable.Repeat(string.Empty, Math.Clamp(config.WorkerCount, 1, 4)).ToArray();
                            p.QueuedFiles = 0;
                        });
                        var files = System.Threading.Channels.Channel.CreateUnbounded<MediaItemInfo>();
                        var writer = LibraryExporter.SyncSourceAsync(config.OutputDirectory, serverBaseUrl, source,
                            new List<MediaItemInfo>(), config.SeparateMoviesAndSeriesFolders, false, true,
                            SharedHttp, cancellationToken, onProgress: (done, _, title, added, _) => UpdateProgress(p =>
                            {
                                p.QueuedFiles = Math.Max(0, p.QueuedFiles - (done - p.ExportedItems));
                                p.ExportedItems = done;
                                if (p.IsExporting) p.CurrentItemTitle = title;
                                p.TotalAdded = result.TotalAdded + added;
                            }), incoming: files.Reader);
                        try
                        {
                            scraped = await progressAdapter.ScrapeItemsAsync(
                            source,
                            SharedHttp,
                            upd =>
                            {
                                UpdateProgress(p =>
                                {
                                    p.Phase = upd.Phase;
                                    p.CurrentItemIndex = upd.CurrentIndex;
                                    p.TotalItems = upd.TotalItems;
                                    p.CurrentItemTitle = upd.CurrentTitle;
                                    p.CatalogFound = upd.CatalogFound;
                                    p.CatalogFailed = Math.Max(p.CatalogFailed, upd.CatalogFailed);
                                    p.CatalogFiltered = Math.Max(p.CatalogFiltered, upd.CatalogFiltered);
                                    p.CatalogUnclassified = Math.Max(p.CatalogUnclassified, upd.CatalogUnclassified);
                                    p.CatalogValid = Math.Max(p.CatalogValid, upd.CatalogValid);
                                    p.CatalogTotalKnown = upd.CatalogTotalKnown;
                                    p.CatalogProcessed = p.CatalogValid + p.CatalogFailed + p.CatalogFiltered + p.CatalogUnclassified;
                                    p.TotalValid = baseValid + p.CatalogValid;
                                    p.TotalInvalid = baseInvalid + p.CatalogFailed;
                                    p.Message = upd.TotalItems > 0
                                        ? $"{source.Name}: {upd.Phase} ({upd.CurrentIndex}/{upd.TotalItems})"
                                        : $"{source.Name}: {upd.Phase}";
                                });
                                if (!string.IsNullOrWhiteSpace(upd.LatestError))
                                {
                                    AddRecentError($"{source.Name}: {upd.LatestError}");
                                }
                            },
                            cancellationToken, item =>
                            {
                                UpdateProgress(p => p.QueuedFiles++);
                                files.Writer.TryWrite(item);
                                if (item.Height > 0)
                                    UpdateProgress(p => p.Quality = $"{item.Title} · {item.Height}p · {item.Kbps} kbps");
                            }, onWorker: (slot, activity) => UpdateProgress(p =>
                            {
                                if (slot < p.Workers.Length) p.Workers[slot] = activity;
                            })).ConfigureAwait(false);
                            UpdateProgress(p =>
                            {
                                p.IsExporting = true;
                                p.ExportTotal = scraped.ValidItems.Count;
                                p.Phase = "Skriver de sidste filer...";
                            });
                        }
                        finally
                        {
                            files.Writer.TryComplete();
                            try { streamed = await writer.ConfigureAwait(false); }
                            finally { UpdateProgress(p => { p.Workers = Array.Empty<string>(); p.QueuedFiles = 0; }); }
                        }
                    }
                    else
                    {
                        scraped = await adapter.ScrapeItemsAsync(source, SharedHttp, cancellationToken).ConfigureAwait(false);
                    }

                    if (scraped.AbortExport)
                    {
                        source.LastError = string.IsNullOrWhiteSpace(scraped.ErrorMessage)
                            ? "Synkronisering afbrudt for at beskytte eksisterende bibliotek."
                            : scraped.ErrorMessage;
                        source.InvalidCount = scraped.CatalogFailed;
                        source.InvalidDetails = scraped.InvalidDetails.Take(50).ToList();
                        totalInvalidOverall += scraped.CatalogFailed;
                        UpdateProgress(p => p.TotalInvalid = totalInvalidOverall);
                        AddRecentError($"{source.Name}: {source.LastError}");
                        hadAbort = true;
                        continue;
                    }

                    UpdateProgress(p =>
                    {
                        p.CatalogFound = scraped.DiscoveredTotal;
                        p.CatalogProcessed = scraped.CatalogProcessed;
                        p.CatalogValid = scraped.CatalogValid;
                        p.CatalogFailed = scraped.CatalogFailed;
                        p.CatalogFiltered = scraped.CatalogFiltered;
                        p.CatalogUnclassified = scraped.CatalogUnclassified;
                        p.TotalValid = result.TotalValid + scraped.ValidKeys.Count;
                        p.TotalInvalid = totalInvalidOverall + scraped.CatalogFailed;
                        p.IsExporting = true;
                        p.ExportedItems = streamed?.ValidCount ?? 0;
                        p.ExportTotal = scraped.ValidItems.Count;
                        p.Phase = "Skriver .strm/.nfo/covers/undertekster...";
                        p.Message = $"{source.Name}: eksporterer {scraped.ValidItems.Count} titler...";
                    });

                    var exported = await LibraryExporter.SyncSourceAsync(
                        config.OutputDirectory,
                        serverBaseUrl,
                        source,
                        streamed == null ? scraped.ValidItems : new List<MediaItemInfo>(),
                        config.SeparateMoviesAndSeriesFolders,
                        config.RemoveInvalidItems,
                        preserveUnseenPrevious: adapter is StreamImdbAdapter || scraped.IsPartial || scraped.HasUncertainErrors,
                        SharedHttp,
                        cancellationToken,
                        scraped.ValidKeys,
                        scraped.ProtectedKeys,
                        (done, total, title, added, removed) => UpdateProgress(p =>
                        {
                            p.ExportedItems = streamed?.ValidCount ?? done;
                            p.ExportTotal = scraped.ValidItems.Count;
                            p.CurrentItemTitle = title;
                            p.TotalAdded = result.TotalAdded + added + (streamed?.AddedCount ?? 0);
                            p.TotalRemoved = result.TotalRemoved + removed;
                        })).ConfigureAwait(false);

                    exported.AddedCount += streamed?.AddedCount ?? 0;
                    if (source.SyncCycleKey != scraped.CycleKey)
                    {
                        source.HdCount = source.FullHdCount = source.QualityCount = 0;
                        source.LastQuality = "";
                        source.RecentQuality.Clear();
                    }
                    foreach (var item in scraped.ValidItems.Where(x => x.Height > 0))
                    {
                        source.QualityCount++;
                        if (item.Height >= 1080) source.FullHdCount++;
                        else if (item.Height >= 720) source.HdCount++;
                        source.LastQuality = $"{item.Title} · {item.Height}p · {item.Kbps} kbps";
                        source.RecentQuality.Insert(0, source.LastQuality);
                        if (source.RecentQuality.Count > 20) source.RecentQuality.RemoveAt(20);
                        changedStreams = true;
                    }
                    // Advance the durable cursor only after export and state-file commit.
                    if (source.SyncCycleKey != scraped.CycleKey) source.InvalidDetails.Clear();
                    source.SyncFilteredIds = scraped.IsPartial ? scraped.FilteredIds : new();
                    source.SyncFailedIds = scraped.IsPartial ? scraped.FailedIds : new();
                    source.SyncCatalogWarning = scraped.IsPartial ? scraped.CatalogWarning : "";
                    source.FilteredCount = scraped.CatalogFiltered;
                    source.UnclassifiedCount = scraped.CatalogUnclassified;
                    source.SyncCycleKey = scraped.IsPartial ? scraped.CycleKey : string.Empty;
                    source.SyncCatalogJson = scraped.IsPartial ? scraped.CatalogJson : string.Empty;
                    source.SyncProcessedIds = scraped.IsPartial ? scraped.ProcessedIds : new List<string>();
                    source.SyncValidKeys = scraped.IsPartial ? scraped.ValidKeys : new List<string>();
                    source.SyncProtectedKeys = scraped.IsPartial ? scraped.ProtectedKeys : new List<string>();
                    source.SyncHadUncertainErrors = scraped.IsPartial && scraped.HasUncertainErrors;
                    source.ValidCount = scraped.ValidKeys.Count;
                    if (scraped.HasUncertainErrors)
                    {
                        var detail = scraped.CatalogWarning;
                        source.LastError = "Kataloget kunne ikke verificeres fuldstændigt. Eksisterende titler bevaret." + (string.IsNullOrWhiteSpace(detail) ? "" : " " + detail);
                        AddRecentError($"{source.Name}: {source.LastError}");
                        hadAbort = true;
                    }
                    else if (scraped.IsPartial && !config.AutoResumePartialSync && scraped.RecommendedRetryDelay != TimeSpan.Zero)
                    {
                        source.LastError = "Delvis synkronisering gemt. Start synkroniseringen igen for at fortsætte.";
                    }
                    source.AddedCount += exported.AddedCount;
                    source.RemovedCount += exported.RemovedCount;
                    source.InvalidCount = scraped.CatalogFailed;
                    source.InvalidDetails = source.InvalidDetails.Concat(scraped.InvalidDetails).Take(50).ToList();

                    result.TotalValid += source.ValidCount;
                    result.TotalAdded += exported.AddedCount;
                    result.TotalRemoved += exported.RemovedCount;
                    totalInvalidOverall += scraped.CatalogFailed;

                    var runNextBatch = scraped.IsPartial
                        && scraped.RecommendedRetryDelay == TimeSpan.Zero && scraped.ProcessedIds.Count > 0;
                    if (scraped.IsPartial && config.AutoResumePartialSync && !runNextBatch)
                    {
                        var delay = scraped.RecommendedRetryDelay
                            ?? TimeSpan.FromMinutes(Math.Clamp(config.PartialSyncDelayMinutes > 0 ? config.PartialSyncDelayMinutes : 5, 1, 120));
                        if (!string.IsNullOrWhiteSpace(scraped.ErrorMessage))
                            source.LastError = scraped.ErrorMessage;
                        partialSourceIds.Add(source.Id);
                        if (!partialDelay.HasValue || delay > partialDelay.Value)
                        {
                            partialDelay = delay;
                        }
                    }

                    UpdateProgress(p =>
                    {
                        p.IsExporting = false;
                        p.TotalValid = result.TotalValid;
                        p.TotalAdded = result.TotalAdded;
                        p.TotalRemoved = result.TotalRemoved;
                        p.TotalInvalid = totalInvalidOverall;
                    });
                    if (!scraped.IsPartial)
                    {
                        UpdateProgress(p => { p.Phase = "Udfylder manglende metadata i Jellyfin"; p.Message = source.Name; });
                        source.MetadataStatus = await LibraryExporter.CoverageAsync(source,config.UpdateNfo ? libraryManager : null,cancellationToken).ConfigureAwait(false);
                    }
                    plugin.SaveConfiguration();
                    if (runNextBatch)
                    {
                        // ValidCount is cumulative for this source. Count it only once.
                        totalInvalidOverall -= scraped.CatalogFailed;
                        result.TotalValid -= source.ValidCount;
                        continuingBatch = true;
                        sIdx--;
                        await Task.Yield();
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    source.LastError = ex.Message;
                    AddRecentError($"{source.Name}: {ex.Message}");
                    hadAbort = true;
                    logger?.LogError(ex, "TinyOnlineSourceJelly fejl ved synkronisering af {SourceName}", source.Name);
                }
            }

            if (includeMovies)
            {
                UpdateProgress(p => p.Phase = "Kontrollerer 123MoviesPlay");
                try
                {
                    var checkedLinks = await LatestMoviesIndex.Streams(plugin.MovieIndexPath,config.OutputDirectory,null,config.RemoveInvalidItems,cancellationToken).ConfigureAwait(false);
                    foreach (var row in checkedLinks)
                    {
                        if (row.EndsWith(" · link fjernet",StringComparison.Ordinal)) { result.TotalRemoved++; changedStreams = true; }
                        else if (row.EndsWith(" · stream klar",StringComparison.Ordinal)) result.TotalValid++;
                        else AddRecentError("123MoviesPlay · "+row);
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                { logger?.LogWarning(ex,"Kunne ikke kontrollere 123MoviesPlay"); }
            }
            plugin.SaveConfiguration();

            if (config.TriggerLibraryScan && libraryManager != null && (changedStreams || (config.UpdateNfo && result.TotalValid > 0) || result.TotalAdded > 0 || result.TotalRemoved > 0))
            {
                UpdateProgress(p =>
                {
                    p.IsExporting = false;
                    p.LibraryScanPercent = 0;
                    p.Phase = "Starter Jellyfin biblioteksscan...";
                    p.Message = "Starter Jellyfin biblioteksscan...";
                });

                try
                {
                    await libraryManager.ValidateMediaLibrary(new Progress<double>(value => UpdateProgress(p => { if (p.IsRunning && p.LibraryScanPercent.HasValue) p.LibraryScanPercent = Math.Clamp(value, 0, 100); })), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning(ex, "Kunne ikke starte automatisk Jellyfin biblioteksscan.");
                }
            }

            var hasPartial = partialDelay.HasValue && config.AutoResumePartialSync;
            if (hasPartial)
            {
                var nextId = string.IsNullOrEmpty(onlySourceId) || onlySourceId == "__pending__" || partialSourceIds.Count > 1 ? "__pending__" : partialSourceIds[0];
                SchedulePartialSync(nextId, partialDelay!.Value, logger);
                var scheduled = GetProgress().NextPartialSyncUtc;
                foreach (var target in targets.Where(t => partialSourceIds.Contains(t.Id)))
                    target.NextPartialSyncUtc = scheduled;
                plugin.SaveConfiguration();
            }

            if (!hadAbort && !hasPartial && config.Sources.Where(x => x.Enabled).All(x => x.SyncCycleKey.Length == 0) &&
                (string.IsNullOrEmpty(onlySourceId) || targets.Count == config.Sources.Count(x => x.Enabled) || onlySourceId == "__pending__"))
            {
                config.LastFullUtc = DateTimeOffset.UtcNow.ToString("O");
                retryAfterUtc = DateTime.MinValue;
                plugin.SaveConfiguration();
            }
            var nextRunUtcText = hasPartial
                ? GetProgress().NextPartialSyncUtc
                : string.Empty;

            result.Success = !hadAbort;
            if (hasPartial)
            {
                result.Message = $"Delvis synkronisering gemt ({result.TotalValid} gyldige, {result.TotalAdded} nye). Fortsætter automatisk kl. {nextRunUtcText}.";
            }
            else if (hadAbort)
            {
                result.Message = $"Synkronisering afsluttet med fejl. {result.TotalValid} gyldige, {result.TotalAdded} nye, {result.TotalRemoved} fjernet. Se de konkrete fejl nedenfor.";
            }
            else
            {
                result.Message = $"Synkronisering færdig: {result.TotalValid} gyldige, {result.TotalAdded} nye, {result.TotalRemoved} fjernet.";
            }

            UpdateProgress(p =>
            {
                p.IsRunning = false;
                p.HasCompleted = true;
                p.Success = result.Success;
                p.PartialSyncScheduled = hasPartial;
                p.NextPartialSyncUtc = nextRunUtcText;
                p.IsExporting = false;
                p.LibraryScanPercent = null;
                p.Phase = hasPartial ? "Venter på næste batch" : (hadAbort ? "Afsluttet med fejl" : "Færdig");
                p.Message = result.Message;
                p.TotalValid = result.TotalValid;
                p.TotalAdded = result.TotalAdded;
                p.TotalRemoved = result.TotalRemoved;
                p.TotalInvalid = totalInvalidOverall;
                p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
            });

            return result;
        }
        catch (OperationCanceledException)
        {
            UpdateProgress(p => { p.IsRunning = false; p.HasCompleted = true; p.Success = false; p.Phase = "Afbrudt"; p.Message = "Synkronisering afbrudt."; p.IsExporting = false; p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"); });
            throw;
        }
        catch (Exception ex)
        {
            UpdateProgress(p => { p.IsRunning = false; p.HasCompleted = true; p.Success = false; p.Phase = "Fejl"; p.Message = ex.Message; p.IsExporting = false; p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"); });
            throw;
        }
        finally
        {
            SyncLock.Release();
        }
    }
}
