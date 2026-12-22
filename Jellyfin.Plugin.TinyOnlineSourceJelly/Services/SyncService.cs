using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    public int TotalUnavailable { get; set; }
    public bool HasWarnings { get; set; }
}

public class SyncProgressSnapshot
{
    public string[] Workers { get; set; } = Array.Empty<string>();
    public string[] WorkerLastActivities { get; set; } = Array.Empty<string>();
    public int ExportWorkerLimit { get; set; }
    public string[] ExportWorkers { get; set; } = Array.Empty<string>();
    public string[] ExportWorkerTitles { get; set; } = Array.Empty<string>();
    public string[] ExportWorkerLastActivities { get; set; } = Array.Empty<string>();
    public int QueuedFiles { get; set; }
    public string WriterActivity { get; set; } = "";
    public string WriterItemTitle { get; set; } = "";
    public string WriterLastActivity { get; set; } = "";
    public List<string> WriterEvents { get; set; } = new();
    public int WorkerLimit { get; set; }
    public int ServerLogicalCpus { get; set; }
    public double? ProcessCpuPercent { get; set; }
    public long ProcessMemoryMb { get; set; }
    public int CatalogUnavailable { get; set; }
    public int CatalogDrm { get; set; }
    public int CatalogMissingLink { get; set; }
    public string CatalogWarning { get; set; } = "";
    public bool HasWarnings { get; set; }
    public List<string> RecentSkipped { get; set; } = new();
    public string Quality { get; set; } = "";
    public bool IsRunning { get; set; }
    public bool IsStopped { get; set; }
    public bool PauseRequested { get; set; }
    public bool StopRequested { get; set; }
    public bool IsPaused { get; set; }
    public bool CanPause { get; set; }
    public bool CanResume { get; set; }
    public bool CanStop { get; set; }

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
    // Synchronizes reservation, retry dispatch and control requests. Only
    // acquire ProgressLock after this lock, never the opposite.
    private static readonly object RunLock = new object();

    private static SyncProgressSnapshot CurrentProgress = new SyncProgressSnapshot();
    private static Timer? PartialRetryTimer;
    private sealed record PendingRetry(string? SourceId, DateTime DueUtc, ILogger? Logger, bool Paused);
    private static PendingRetry? scheduledRetry;
    private static SyncRunControl? activeRun;
    private static long lastResourceSample = 0;
    private static TimeSpan lastProcessCpu = TimeSpan.Zero;
    private static double? processCpuPercent;
    private static long processMemoryMb;

    // Sampling uses server-side process CPU, not browser CPU or an invented network speed.
    // Normalize to the logical processors available to the Jellyfin process.
    private static void SampleProcessResources()
    {
        var ticks = Stopwatch.GetTimestamp();
        if (lastResourceSample != 0 && Stopwatch.GetElapsedTime(lastResourceSample, ticks).TotalSeconds < 1) return;
        try
        {
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            if (lastResourceSample != 0)
            {
                var elapsed = Stopwatch.GetElapsedTime(lastResourceSample, ticks).TotalSeconds;
                processCpuPercent = Math.Round(Math.Clamp((cpu - lastProcessCpu).TotalSeconds /
                    (elapsed * Math.Max(1, Environment.ProcessorCount)) * 100, 0, 100), 1);
            }
            lastResourceSample = ticks;
            lastProcessCpu = cpu;
            processMemoryMb = process.WorkingSet64 / (1024 * 1024);
        }
        catch { processCpuPercent = null; processMemoryMb = 0; }
    }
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
        new DrtvAdapter(),
    };

    private static Timer? intervalTimer;
    private static DateTime retryAfterUtc;

    public static void StartIntervalTimer(ILibraryManager manager, ILogger logger)
    {
        lock (RunLock)
        {
            intervalTimer ??= new Timer(async _ =>
            {
                try
                {
                    var config = Plugin.Instance?.Configuration;
                    if (config == null || config.CatalogIntervalHours <= 0 ||
                        !config.Sources.Any(x => x.Enabled && x.IsSupported()) || GetProgress().IsRunning) return;
                    var lastText = string.IsNullOrEmpty(config.LastCatalogAttemptUtc) ? config.LastFullUtc : config.LastCatalogAttemptUtc;
                    if (!DateTimeOffset.TryParse(lastText, out var last) ||
                        last.AddHours(Math.Clamp(config.CatalogIntervalHours, 1, 8760)) > DateTimeOffset.UtcNow) return;
                    SyncRunControl? control;
                    lock (RunLock)
                    {
                        if (scheduledRetry != null || DateTime.UtcNow < retryAfterUtc) return;
                        control = ReserveLocked();
                        if (control == null) return;
                        retryAfterUtc = DateTime.UtcNow.AddMinutes(15);
                    }
                    await RunSyncInternalAsync(null, manager, logger, CancellationToken.None, control).ConfigureAwait(false);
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
        if (!source.IsSupported()) return null;
        if (!string.IsNullOrWhiteSpace(source.Provider) &&
            !string.Equals(source.Provider, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return GetAdapterByKey(source.Provider);
        }

        return Adapters.FirstOrDefault(a => a.CanHandle(source.Url));
    }

    public static SyncProgressSnapshot GetProgress()
    {
        lock (RunLock)
        lock (ProgressLock)
        {
            var control = activeRun;
            var pending = scheduledRetry;
            var status = control?.Status ?? default;
            var isPaused = status.IsPaused || (control == null && pending?.Paused == true);
            var pauseRequested = status.PauseRequested || (control == null && pending?.Paused == true);
            var stopping = status.StopRequested;
            var nextText = pending is { Paused: false } ? pending.DueUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'") : "";
            var canPause = control != null ? control.SupportsPause && CurrentProgress.IsRunning && !pauseRequested && !stopping : pending is { Paused: false };
            var canResume = control != null ? pauseRequested && !stopping : pending?.Paused == true;
            var canStop = control != null ? CurrentProgress.IsRunning && !stopping : pending != null;
            var overrideState = stopping ? ("Stopper…", "Stop er anmodet. Afventer afslutning af igangværende arbejde.")
                : isPaused ? ("På pause", "Synkroniseringen er sat på pause.")
                : pauseRequested ? ("Sætter på pause…", "Afventer, at igangværende arbejde er færdigt.")
                : (CurrentProgress.Phase, CurrentProgress.Message);

            SampleProcessResources();
            return new SyncProgressSnapshot
            {
                Workers = CurrentProgress.Workers.ToArray(),
                WorkerLastActivities = CurrentProgress.WorkerLastActivities.ToArray(),
                WorkerLimit = CurrentProgress.WorkerLimit > 0 ? CurrentProgress.WorkerLimit : Plugin.Instance?.Configuration.EffectiveWorkerCount() ?? 2,
                ExportWorkerLimit = CurrentProgress.ExportWorkerLimit > 0 ? CurrentProgress.ExportWorkerLimit : Plugin.Instance?.Configuration.EffectiveExportWorkerCount() ?? 2,
                ExportWorkers = CurrentProgress.ExportWorkers.ToArray(),
                ExportWorkerTitles = CurrentProgress.ExportWorkerTitles.ToArray(),
                ExportWorkerLastActivities = CurrentProgress.ExportWorkerLastActivities.ToArray(),
                WriterActivity = CurrentProgress.WriterActivity,
                WriterItemTitle = CurrentProgress.WriterItemTitle,
                WriterLastActivity = CurrentProgress.WriterLastActivity,
                WriterEvents = new List<string>(CurrentProgress.WriterEvents),
                ServerLogicalCpus = Environment.ProcessorCount,
                ProcessCpuPercent = processCpuPercent,
                ProcessMemoryMb = processMemoryMb,
                CatalogUnavailable = CurrentProgress.CatalogUnavailable,
                CatalogDrm = CurrentProgress.CatalogDrm,
                CatalogMissingLink = CurrentProgress.CatalogMissingLink,
                CatalogWarning = CurrentProgress.CatalogWarning,
                HasWarnings = CurrentProgress.HasWarnings,
                RecentSkipped = new List<string>(CurrentProgress.RecentSkipped),
                QueuedFiles = CurrentProgress.QueuedFiles,
                Quality = CurrentProgress.Quality,
                IsRunning = CurrentProgress.IsRunning || stopping,
                IsStopped = CurrentProgress.IsStopped,
                PauseRequested = pauseRequested,
                StopRequested = stopping,
                IsPaused = isPaused,
                CanPause = canPause,
                CanResume = canResume,
                CanStop = canStop,
                HasCompleted = !stopping && CurrentProgress.HasCompleted,
                Success = CurrentProgress.Success,
                PartialSyncScheduled = pending != null,
                NextPartialSyncUtc = nextText,
                CurrentSourceName = CurrentProgress.CurrentSourceName,
                Phase = overrideState.Item1,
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
                Message = overrideState.Item2,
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

    private static string BriefActivity(string value) =>
        value.Length <= 220 ? value : value[..217] + "...";

    private static void ReportTitleWorker(int slot, string activity)
    {
        lock (ProgressLock)
        {
            if (slot < 0 || slot >= CurrentProgress.Workers.Length) return;
            if (CurrentProgress.WorkerLastActivities.Length != CurrentProgress.Workers.Length)
                CurrentProgress.WorkerLastActivities = new string[CurrentProgress.Workers.Length];
            CurrentProgress.Workers[slot] = BriefActivity(activity);
            if (!string.IsNullOrWhiteSpace(activity))
                CurrentProgress.WorkerLastActivities[slot] = BriefActivity(activity);
        }
    }

    private static void ReportExportWorker(int slot, string title, string activity)
    {
        lock (ProgressLock)
        {
            var p = CurrentProgress;
            if (slot < 0 || slot >= p.ExportWorkers.Length) return;
            p.ExportWorkers[slot] = BriefActivity(activity);
            p.ExportWorkerTitles[slot] = BriefActivity(title);
            // Maintain a truthful representative for older cached frontends.
            var representative = Array.FindIndex(p.ExportWorkers, value => !string.IsNullOrWhiteSpace(value)
                && !value.StartsWith("Venter", StringComparison.OrdinalIgnoreCase));
            p.WriterActivity = representative >= 0 ? p.ExportWorkers[representative] : "";
            p.WriterItemTitle = representative >= 0 ? p.ExportWorkerTitles[representative] : "";
            if (!string.IsNullOrWhiteSpace(activity) && !activity.StartsWith("Venter", StringComparison.OrdinalIgnoreCase))
            {
                var described = BriefActivity(activity + (string.IsNullOrWhiteSpace(title) ? "" : " · " + title));
                p.ExportWorkerLastActivities[slot] = described;
                p.WriterLastActivity = described;
                p.WriterEvents.Add($"{DateTime.UtcNow:HH:mm:ss} · E{slot + 1} · {described}");
                if (p.WriterEvents.Count > 8) p.WriterEvents.RemoveAt(0);
            }
        }
    }

    private static void InitializeExportWorkers(SyncProgressSnapshot p, int count)
    {
        p.ExportWorkerLimit = count;
        p.ExportWorkers = Enumerable.Repeat(string.Empty, count).ToArray();
        p.ExportWorkerTitles = Enumerable.Repeat(string.Empty, count).ToArray();
        p.ExportWorkerLastActivities = Enumerable.Repeat(string.Empty, count).ToArray();
    }

    private static void ClearExportWorkers(SyncProgressSnapshot p)
    {
        Array.Fill(p.ExportWorkers, string.Empty);
        Array.Fill(p.ExportWorkerTitles, string.Empty);
        p.WriterActivity = "";
    }

    private static void ReportWriter(string activity)
    {
        lock (ProgressLock)
        {
            var isTitleStep = activity.StartsWith("Skriver ", StringComparison.Ordinal)
                || activity.StartsWith("Henter ", StringComparison.Ordinal)
                || (activity.StartsWith("Gemmer ", StringComparison.Ordinal) && activity != "Gemmer eksportregister");
            // The slot callback is authoritative. Legacy aggregated writer status
            // cannot associate a global title with parallel export operations.
            if (CurrentProgress.ExportWorkers.Length > 0) return;
            var described = isTitleStep && !string.IsNullOrWhiteSpace(CurrentProgress.WriterItemTitle)
                ? BriefActivity(activity + " · " + CurrentProgress.WriterItemTitle) : activity;
            if (CurrentProgress.WriterActivity == described) return;
            CurrentProgress.WriterActivity = described;
            if (string.IsNullOrWhiteSpace(described)) return;
            if (activity != "Venter på titler") CurrentProgress.WriterLastActivity = described;
            CurrentProgress.WriterEvents.Add($"{DateTime.UtcNow:HH:mm:ss} · {described}");
            if (CurrentProgress.WriterEvents.Count > 8) CurrentProgress.WriterEvents.RemoveAt(0);
        }
    }

    private static void AddRecentSkipped(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return;
        lock (ProgressLock)
        {
            CurrentProgress.RecentSkipped.Add(detail);
            if (CurrentProgress.RecentSkipped.Count > 20) CurrentProgress.RecentSkipped.RemoveAt(0);
        }
    }

    private static void ClearScheduledPartialTimerLocked()
    {
        PartialRetryTimer?.Dispose();
        PartialRetryTimer = null;
        scheduledRetry = null;
    }

    // The global sync gate must be held: source configuration may be
    // changing until the active run has completely settled.
    private static void ClearStoppedRetryHints(ILogger? logger = null)
    {
        var plugin = Plugin.Instance;
        if (plugin == null) return;
        var changed = false;
        foreach (var source in plugin.Configuration.Sources)
        {
            if (string.IsNullOrEmpty(source.NextPartialSyncUtc)) continue;
            source.NextPartialSyncUtc = "";
            changed = true;
        }
        if (!changed) return;
        try { plugin.SaveConfiguration(); }
        catch (Exception ex) { logger?.LogWarning(ex, "Kunne ikke gemme ryddede genoptagelsestidspunkter."); }
    }

    private static void SetPendingRetryLocked(PendingRetry pending)
    {
        ClearScheduledPartialTimerLocked();
        scheduledRetry = pending;
        if (pending.Paused) return;
        var delay = pending.DueUtc - DateTime.UtcNow;
        if (delay < TimeSpan.FromSeconds(1)) delay = TimeSpan.FromSeconds(1);
        PartialRetryTimer = new Timer(async _ =>
        {
            SyncRunControl? control;
            lock (RunLock)
            {
                // Both the identity check and the reservation happen under
                // RunLock. A queued timer cannot resurrect a stopped retry.
                if (!ReferenceEquals(scheduledRetry, pending)) return;
                control = ReserveLocked();
                if (control == null)
                {
                    SetPendingRetryLocked(pending with { DueUtc = DateTime.UtcNow.AddMinutes(1) });
                    return;
                }
            }
            try
            {
                await RunSyncInternalAsync(pending.SourceId, LastLibraryManager, pending.Logger, CancellationToken.None, control).ConfigureAwait(false);
            }
            catch (Exception ex) { pending.Logger?.LogError(ex, "Automatisk fortsættelse fejlede"); }
        }, null, delay, Timeout.InfiniteTimeSpan);
    }

    private static bool SchedulePartialSync(string? sourceId, TimeSpan delay, ILogger? logger, SyncRunControl owner)
    {
        lock (RunLock)
        {
            if (!ReferenceEquals(activeRun, owner) || owner.Status.StopRequested) return false;
            var due = DateTime.UtcNow.Add(delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay);
            SetPendingRetryLocked(new PendingRetry(sourceId, due, logger, owner.Status.PauseRequested));
            return true;
        }
    }

    private static SyncRunControl? ReserveLocked(bool supportsPause = true, bool clearRetry = true)
    {
        if (!SyncLock.Wait(0)) return null;
        var control = new SyncRunControl(supportsPause);
        activeRun = control;
        if (clearRetry) ClearScheduledPartialTimerLocked();
        ResetProgress();
        return control;
    }

    private static async Task ReleaseRunAsync(SyncRunControl control)
    {
        try { await control.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            lock (RunLock)
            {
                if (ReferenceEquals(activeRun, control))
                {
                    if (control.Status.StopRequested)
                    {
                        ClearScheduledPartialTimerLocked();
                        ClearStoppedRetryHints();
                        UpdateProgress(p =>
                        {
                            p.IsRunning = false; p.IsStopped = true; p.HasCompleted = true; p.Success = false;
                            p.Phase = "Stoppet"; p.Message = "Synkroniseringen er stoppet. Færdige filer er bevaret.";
                            p.PartialSyncScheduled = false; p.NextPartialSyncUtc = "";
                            p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
                        });
                    }
                    activeRun = null;
                }
                SyncLock.Release();
            }
        }
    }

    public static SyncResultDto ControlSync(string action)
    {
        lock (RunLock)
        {
            if (action is not ("pause" or "resume" or "stop"))
                return new() { Message = "Ukendt synkroniseringshandling." };
            if (activeRun is { } control)
            {
                lock (ProgressLock)
                    if (!CurrentProgress.IsRunning && scheduledRetry == null)
                        return new() { Message = "Den aktive opgave er allerede afsluttet." };
                var accepted = action switch { "pause" => control.Pause(), "resume" => control.Resume(), _ => control.Stop() };
                if (!accepted) return new() { Message = "Handlingen er ikke tilgængelig for den aktive opgave." };
                if (action == "stop")
                {
                    ClearScheduledPartialTimerLocked();
                    DeferAutomaticIntervalLocked();
                }
                else if (scheduledRetry is { } pendingDuringRun)
                {
                    SetPendingRetryLocked(pendingDuringRun with { Paused = action == "pause" });
                }
                return new() { Success = true, Message = action switch
                {
                    "pause" => "Pause anmodet. Igangværende arbejde bliver gjort færdigt.",
                    "resume" => "Synkroniseringen fortsætter.",
                    _ => "Stop anmodet. Igangværende arbejde afsluttes.",
                } };
            }

            if (scheduledRetry is not { } pending) return new() { Message = "Der er ingen synkronisering eller ventende fortsættelse." };
            if (action == "pause" && !pending.Paused)
            {
                SetPendingRetryLocked(pending with { Paused = true });
                return new() { Success = true, Message = "Automatisk fortsættelse er sat på pause." };
            }
            if (action == "resume" && pending.Paused)
            {
                SetPendingRetryLocked(pending with { Paused = false });
                UpdateProgress(p =>
                {
                    p.Phase = "Venter på næste batch";
                    p.Message = "Automatisk fortsættelse er genoptaget; den oprindelige ventetid respekteres.";
                });
                return new() { Success = true, Message = "Automatisk fortsættelse er genoptaget." };
            }
            if (action == "stop")
            {
                ClearScheduledPartialTimerLocked();
                DeferAutomaticIntervalLocked();
                if (SyncLock.Wait(0))
                {
                    try { ClearStoppedRetryHints(pending.Logger); }
                    finally { SyncLock.Release(); }
                }
                UpdateProgress(p =>
                {
                    p.IsRunning = false; p.IsStopped = true; p.HasCompleted = true; p.Success = false;
                    p.Phase = "Stoppet"; p.Message = "Automatisk fortsættelse er stoppet. Færdige filer er bevaret.";
                    p.PartialSyncScheduled = false; p.NextPartialSyncUtc = "";
                    p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
                });
                return new() { Success = true, Message = "Automatisk fortsættelse er stoppet." };
            }
            return new() { Message = "Handlingen er ikke tilgængelig for den ventende fortsættelse." };
        }
    }

    private static void DeferAutomaticIntervalLocked()
    {
        var hours = Math.Clamp(Plugin.Instance?.Configuration.CatalogIntervalHours ?? 1, 1, 8760);
        retryAfterUtc = DateTime.UtcNow.AddHours(hours);
    }

    public static SyncResultDto StartSyncInBackground(
        string? onlySourceId,
        ILibraryManager? libraryManager,
        ILogger? logger)
    {
        SyncRunControl? control;
        lock (RunLock)
        {
            if (scheduledRetry?.Paused == true) return new() { Message = "Genoptag eller stop den pausede synkronisering først." };
            control = ReserveLocked();
        }
        if (control == null)
            return new SyncResultDto { Success = false, Message = "En synkronisering kører allerede." };

        _ = Task.Run(async () =>
        {
            try { await RunSyncInternalAsync(onlySourceId, libraryManager, logger, CancellationToken.None, control).ConfigureAwait(false); }
            catch (Exception ex) { logger?.LogError(ex, "Uventet fejl i baggrundssynkronisering for TinyOnlineSourceJelly"); }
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
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (RunLock)
        {
            if (scheduledRetry?.Paused == true)
                return Task.FromResult(new SyncResultDto { Message = "Genoptag eller stop den pausede synkronisering først." });
            var control = ReserveLocked();
            return control == null
                ? Task.FromResult(new SyncResultDto { Success = false, Message = "En synkronisering kører allerede." })
                : RunSyncInternalAsync(onlySourceId, libraryManager, logger, cancellationToken, control);
        }
    }

    private static async Task<SyncResultDto> RunSyncInternalAsync(
        string? onlySourceId,
        ILibraryManager? libraryManager,
        ILogger? logger,
        CancellationToken externalCancellationToken,
        SyncRunControl control)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(externalCancellationToken, control.Token);
        var cancellationToken = linked.Token;
        try
        {
        // Do not execute user-controlled I/O while the caller holds RunLock.
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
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
                ? config.Sources.Where(s => s.Enabled && s.IsSupported()).ToList()
                : onlySourceId == "__pending__"
                    ? config.Sources.Where(s => s.Enabled && s.IsSupported() && !string.IsNullOrEmpty(s.SyncCycleKey)).ToList()
                    : config.Sources.Where(s => s.Enabled && s.IsSupported() && string.Equals(s.Id, onlySourceId, StringComparison.OrdinalIgnoreCase)).ToList();

            if (targets.Count == 0)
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
                p.RecentSkipped.Clear();
                p.HasWarnings = false;
                p.CatalogWarning = "";
                if (string.IsNullOrWhiteSpace(p.StartedUtc))
                {
                    p.StartedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
                }
            });

            var result = new SyncResultDto { Success = true };
            var hadAbort = false;
            var hadCatalogWarning = false;
            var changedStreams = false;
            var totalInvalidOverall = 0;
            var totalUnavailableOverall = 0;
            TimeSpan? partialDelay = null;
            var partialSourceIds = new List<string>();

            var continuingBatch = false;
            var manualPartial = false;
            for (var sIdx = 0; sIdx < targets.Count; sIdx++)
            {
                var source = targets[sIdx];
                var exportParallelism = config.EffectiveExportWorkerCount();
                var previousBatch = continuingBatch;
                continuingBatch = false;
                cancellationToken.ThrowIfCancellationRequested();
                source.LastSyncUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'");
                source.NextPartialSyncUtc = string.Empty;
                source.LastError = string.Empty;
                if (!previousBatch)
                {
                    source.AddedCount = source.RemovedCount = source.InvalidCount = 0;
                    source.DrmCount = source.MissingLinkCount = source.UnavailableCount = 0;
                    source.CatalogWarning = "";
                    if (string.IsNullOrEmpty(source.SyncCycleKey))
                    {
                        source.InvalidDetails = new List<string>();
                        source.SkipDetails = new List<string>();
                    }
                }

                UpdateProgress(p =>
                {
                    p.CurrentSourceIndex = sIdx + 1;
                    p.CurrentSourceName = source.Name;
                    p.CatalogFound = 0;
                    p.CatalogProcessed = 0;
                    p.HasCatalogCounts = true;
                    p.CatalogFailed = p.CatalogFiltered = p.CatalogUnclassified = 0;
                    p.CatalogDrm = p.CatalogUnavailable = p.CatalogMissingLink = 0;
                    p.CatalogWarning = "";
                    p.WriterActivity = "";
                    InitializeExportWorkers(p, exportParallelism);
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
                            p.WorkerLimit = config.EffectiveWorkerCount();
                            p.Workers = Enumerable.Repeat(string.Empty, p.WorkerLimit).ToArray();
                            p.QueuedFiles = 0;
                        });
                        // Ready titles flow directly into the independent export pool.
                        // The producer callback is synchronous; the existing catalog
                        // batch limit bounds the normal backlog without blocking a
                        // title worker while an export pause is in effect.
                        using var pipelineCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        var pipelineToken = pipelineCancellation.Token;
                        var files = System.Threading.Channels.Channel.CreateUnbounded<MediaItemInfo>();
                        var writerTask = LibraryExporter.SyncSourceAsync(config.OutputDirectory, serverBaseUrl, source,
                            new List<MediaItemInfo>(), config.SeparateMoviesAndSeriesFolders, false, true,
                            SharedHttp, pipelineToken, onProgress: (done, _, title, added, _) => UpdateProgress(p =>
                            {
                                p.QueuedFiles = Math.Max(0, p.QueuedFiles - (done - p.ExportedItems));
                                p.ExportedItems = done;
                                p.WriterItemTitle = title;
                                if (p.IsExporting) p.CurrentItemTitle = title;
                                p.TotalAdded = result.TotalAdded + added;
                            }), incoming: files.Reader,
                            onWriter: ReportWriter, control: control,
                            exportWorkerCount: exportParallelism, onExportWorker: ReportExportWorker);
                        async Task<ExportSummary> ObserveWriterAsync()
                        {
                            try { return await writerTask.ConfigureAwait(false); }
                            catch
                            {
                                // A broken disk/exporter must not keep fetching the
                                // rest of DR or advance the durable sync cursor.
                                await pipelineCancellation.CancelAsync().ConfigureAwait(false);
                                throw;
                            }
                        }
                        var writer = ObserveWriterAsync();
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
                                    p.CatalogDrm = Math.Max(p.CatalogDrm, upd.CatalogDrm);
                                    p.CatalogMissingLink = Math.Max(p.CatalogMissingLink, upd.CatalogMissingLink);
                                    p.CatalogUnavailable = p.CatalogDrm + p.CatalogMissingLink;
                                    if (!string.IsNullOrWhiteSpace(upd.CatalogWarning)) p.CatalogWarning = upd.CatalogWarning;
                                    p.CatalogFiltered = Math.Max(p.CatalogFiltered, upd.CatalogFiltered);
                                    p.CatalogUnclassified = Math.Max(p.CatalogUnclassified, upd.CatalogUnclassified);
                                    p.CatalogValid = Math.Max(p.CatalogValid, upd.CatalogValid);
                                    p.CatalogTotalKnown = upd.CatalogTotalKnown;
                                    p.CatalogProcessed = p.CatalogValid + p.CatalogFailed + p.CatalogUnavailable + p.CatalogFiltered + p.CatalogUnclassified;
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
                                if (!string.IsNullOrWhiteSpace(upd.LatestSkipped))
                                    AddRecentSkipped($"{source.Name}: {upd.LatestSkipped}");
                            },
                            pipelineToken, item =>
                            {
                                pipelineToken.ThrowIfCancellationRequested();
                                UpdateProgress(p => { p.QueuedFiles++; p.ExportTotal++; });
                                if (!files.Writer.TryWrite(item)) throw new IOException("Eksportkøen er lukket.");
                                if (item.Height > 0)
                                    UpdateProgress(p => p.Quality = $"{item.Title} · {item.Height}p · {item.Kbps} kbps");
                            }, onWorker: ReportTitleWorker, control: control).ConfigureAwait(false);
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
                            finally { UpdateProgress(p => { p.Workers = Array.Empty<string>(); p.QueuedFiles = 0; ClearExportWorkers(p); }); }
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
                        source.DrmCount = scraped.CatalogDrm;
                        source.MissingLinkCount = scraped.CatalogMissingLink;
                        source.UnavailableCount = scraped.CatalogUnavailable;
                        source.AddFailureDetails(scraped.InvalidDetails);
                        MergeSkipped(source, scraped);
                        plugin.SaveConfiguration();
                        totalInvalidOverall += scraped.CatalogFailed;
                        totalUnavailableOverall += scraped.CatalogUnavailable;
                        result.TotalUnavailable = totalUnavailableOverall;
                        UpdateProgress(p => { p.TotalInvalid = totalInvalidOverall; p.CatalogFailed = scraped.CatalogFailed;
                            p.CatalogDrm = scraped.CatalogDrm; p.CatalogMissingLink = scraped.CatalogMissingLink;
                            p.CatalogUnavailable = scraped.CatalogUnavailable; });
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
                        p.CatalogDrm = scraped.CatalogDrm;
                        p.CatalogMissingLink = scraped.CatalogMissingLink;
                        p.CatalogUnavailable = scraped.CatalogUnavailable;
                        p.CatalogWarning = scraped.CatalogWarning;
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
                        preserveUnseenPrevious: scraped.IsPartial || scraped.HasUncertainErrors,
                        SharedHttp,
                        cancellationToken,
                        scraped.ValidKeys,
                        scraped.ProtectedKeys,
                        (done, total, title, added, removed) => UpdateProgress(p =>
                        {
                            p.ExportedItems = streamed?.ValidCount ?? done;
                            p.WriterItemTitle = title;
                            p.ExportTotal = scraped.ValidItems.Count;
                            p.CurrentItemTitle = title;
                            p.TotalAdded = result.TotalAdded + added + (streamed?.AddedCount ?? 0);
                            p.TotalRemoved = result.TotalRemoved + removed;
                        }), confirmedUnavailableKeys: scraped.IsPartial ? null : scraped.ConfirmedUnavailableKeys,
                        onWriter: ReportWriter, control: control,
                        exportWorkerCount: exportParallelism, onExportWorker: ReportExportWorker).ConfigureAwait(false);
                    UpdateProgress(ClearExportWorkers);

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
                    if (source.SyncCycleKey != scraped.CycleKey)
                    {
                        source.InvalidDetails.Clear();
                        source.SkipDetails.Clear();
                    }
                    source.SyncFilteredIds = scraped.IsPartial ? scraped.FilteredIds : new();
                    source.SyncFailedIds = scraped.IsPartial ? scraped.FailedIds : new();
                    source.SyncDrmIds = scraped.IsPartial ? scraped.DrmIds : new();
                    source.SyncUnavailableIds = scraped.IsPartial ? scraped.UnavailableIds : new();
                    source.SyncCatalogWarning = scraped.IsPartial ? scraped.CatalogWarning : "";
                    source.SyncHasOnlyRetiredListWarnings = scraped.IsPartial && scraped.HasOnlyRetiredListWarnings;
                    source.FilteredCount = scraped.CatalogFiltered;
                    source.UnclassifiedCount = scraped.CatalogUnclassified;
                    source.SyncCycleKey = scraped.IsPartial ? scraped.CycleKey : string.Empty;
                    source.SyncCatalogJson = scraped.IsPartial ? scraped.CatalogJson : string.Empty;
                    source.SyncProcessedIds = scraped.IsPartial ? scraped.ProcessedIds : new List<string>();
                    source.SyncValidKeys = scraped.IsPartial ? scraped.ValidKeys : new List<string>();
                    source.SyncProtectedKeys = scraped.IsPartial ? scraped.ProtectedKeys : new List<string>();
                    source.SyncConfirmedUnavailableKeys = scraped.IsPartial ? scraped.ConfirmedUnavailableKeys : new();
                    source.SyncHadUncertainErrors = scraped.IsPartial && scraped.HasUncertainErrors;
                    source.ValidCount = scraped.ValidKeys.Count;
                    if (scraped.HasUncertainErrors)
                    {
                        var detail = scraped.CatalogWarning;
                        source.CatalogWarning = "Kataloget er ikke fuldt verificeret; ukendte eksisterende titler er bevaret." + (string.IsNullOrWhiteSpace(detail) ? "" : " " + detail);
                        hadCatalogWarning = true;
                        if (!scraped.HasOnlyRetiredListWarnings)
                        {
                            source.LastError = "Teknisk katalogfejl. Se katalogadvarslen.";
                            hadAbort = true;
                        }
                        UpdateProgress(p => { p.HasWarnings = true; p.CatalogWarning = source.CatalogWarning; });
                    }
                    else if (scraped.IsPartial && !config.AutoResumePartialSync && scraped.RecommendedRetryDelay != TimeSpan.Zero)
                    {
                        source.LastError = "Delvis synkronisering gemt. Start synkroniseringen igen for at fortsætte.";
                    }
                    source.AddedCount += exported.AddedCount;
                    source.RemovedCount += exported.RemovedCount;
                    source.InvalidCount = scraped.CatalogFailed;
                    source.DrmCount = scraped.CatalogDrm;
                    source.MissingLinkCount = scraped.CatalogMissingLink;
                    source.UnavailableCount = scraped.CatalogUnavailable;
                    source.AddFailureDetails(scraped.InvalidDetails);
                    MergeSkipped(source, scraped);

                    result.TotalValid += source.ValidCount;
                    result.TotalAdded += exported.AddedCount;
                    result.TotalRemoved += exported.RemovedCount;
                    totalInvalidOverall += scraped.CatalogFailed;
                    totalUnavailableOverall += scraped.CatalogUnavailable;
                    result.TotalUnavailable = totalUnavailableOverall;

                    var runNextBatch = scraped.IsPartial
                        && scraped.RecommendedRetryDelay == TimeSpan.Zero && scraped.ProcessedIds.Count > 0;
                    if (scraped.IsPartial && !config.AutoResumePartialSync && !runNextBatch) manualPartial = true;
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
                    plugin.SaveConfiguration(); // completed exporter state and cursor are durable before optional coverage
                    if (!scraped.IsPartial)
                    {
                        UpdateProgress(p => { p.Phase = "Udfylder manglende metadata i Jellyfin"; p.Message = source.Name; });
                        source.MetadataStatus = await LibraryExporter.CoverageAsync(source,config.UpdateNfo ? libraryManager : null,cancellationToken,control).ConfigureAwait(false);
                        plugin.SaveConfiguration();
                    }
                    if (runNextBatch)
                    {
                        // ValidCount is cumulative for this source. Count it only once.
                        totalInvalidOverall -= scraped.CatalogFailed;
                        totalUnavailableOverall -= scraped.CatalogUnavailable;
                        result.TotalValid -= source.ValidCount;
                        continuingBatch = true;
                        sIdx--;
                        await Task.Yield();
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    UpdateProgress(p => p.WriterActivity = "");
                    source.LastError = $"Synkronisering fejlede ({ex.GetType().Name}). Ingen generel oprydning." ;
                    source.AddFailureDetails(new[] { source.LastError });
                    AddRecentError($"{source.Name}: {source.LastError}");
                    hadAbort = true;
                    logger?.LogError(ex, "TinyOnlineSourceJelly fejl ved synkronisering af {SourceName}", source.Name);
                }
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
                    using var unit = await control.EnterAsync(cancellationToken).ConfigureAwait(false);
                    await libraryManager.ValidateMediaLibrary(new Progress<double>(value => UpdateProgress(p => { if (p.IsRunning && p.LibraryScanPercent.HasValue) p.LibraryScanPercent = Math.Clamp(value, 0, 100); })), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    hadAbort = true;
                    AddRecentError("Jellyfin biblioteksscan kunne ikke startes (" + ex.GetType().Name + ").");
                    logger?.LogWarning(ex, "Kunne ikke starte automatisk Jellyfin biblioteksscan.");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var hasPartial = partialDelay.HasValue && config.AutoResumePartialSync;
            if (hasPartial)
            {
                var nextId = string.IsNullOrEmpty(onlySourceId) || onlySourceId == "__pending__" || partialSourceIds.Count > 1 ? "__pending__" : partialSourceIds[0];
                hasPartial = SchedulePartialSync(nextId, partialDelay!.Value, logger, control);
                cancellationToken.ThrowIfCancellationRequested();
                var scheduled = GetProgress().NextPartialSyncUtc;
                foreach (var target in targets.Where(t => partialSourceIds.Contains(t.Id)))
                    target.NextPartialSyncUtc = scheduled;
                plugin.SaveConfiguration();
            }

            if (!hasPartial && (string.IsNullOrEmpty(onlySourceId) || targets.Count == config.Sources.Count(x => x.Enabled && x.IsSupported()) || onlySourceId == "__pending__"))
            {
                config.LastCatalogAttemptUtc = DateTimeOffset.UtcNow.ToString("O");
                plugin.SaveConfiguration();
            }
            if (!hadAbort && !hadCatalogWarning && totalInvalidOverall == 0 && !hasPartial && config.Sources.Where(x => x.Enabled && x.IsSupported()).All(x => x.SyncCycleKey.Length == 0) &&
                (string.IsNullOrEmpty(onlySourceId) || targets.Count == config.Sources.Count(x => x.Enabled && x.IsSupported()) || onlySourceId == "__pending__"))
            {
                config.LastFullUtc = DateTimeOffset.UtcNow.ToString("O");
                lock (RunLock)
                    if (!control.Status.StopRequested) retryAfterUtc = DateTime.MinValue;
                plugin.SaveConfiguration();
            }
            var nextRunUtcText = hasPartial
                ? GetProgress().NextPartialSyncUtc
                : string.Empty;

            result.TotalUnavailable = totalUnavailableOverall;
            result.HasWarnings = hadCatalogWarning || manualPartial;
            result.Success = !hadAbort && totalInvalidOverall == 0;
            if (hasPartial)
            {
                result.Message = $"Delvis synkronisering gemt ({result.TotalValid} gyldige, {result.TotalAdded} nye). Fortsætter automatisk kl. {nextRunUtcText}.";
            }
            else if (manualPartial && result.Success)
            {
                result.Message = "Delvis synkronisering gemt. Start synkronisering igen for at fortsætte.";
            }
            else if (!result.Success)
            {
                result.Message = $"Synkronisering afsluttet med fejl. {result.TotalValid} gyldige, {result.TotalAdded} nye, {result.TotalRemoved} fjernet. Se de konkrete fejl nedenfor.";
            }
            else if (hadCatalogWarning)
            {
                result.Message = $"Synkronisering færdig med katalogadvarsel: {result.TotalValid} gyldige, {totalUnavailableOverall} utilgængelige. Ukendte titler bevaret.";
            }
            else
            {
                result.Message = $"Synkronisering færdig: {result.TotalValid} gyldige, {totalUnavailableOverall} utilgængelige, {result.TotalAdded} nye, {result.TotalRemoved} fjernet.";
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
                p.Phase = hasPartial ? "Venter på næste batch" : (!result.Success ? "Afsluttet med fejl" : manualPartial ? "Delvis synkronisering gemt" : hadCatalogWarning ? "Færdig med katalogadvarsel" : "Færdig");
                p.HasWarnings = result.HasWarnings;
                ClearExportWorkers(p);
                p.Workers = Array.Empty<string>();
                p.Message = result.Message;
                p.TotalValid = result.TotalValid;
                p.TotalAdded = result.TotalAdded;
                p.TotalRemoved = result.TotalRemoved;
                p.TotalInvalid = totalInvalidOverall;
                p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
            });

            return result;
        }
        catch (OperationCanceledException) when (control.Status.StopRequested)
        {
            return new SyncResultDto { Success = false, Message = "Synkroniseringen er stoppet. Færdige filer er bevaret." };
        }
        catch (OperationCanceledException)
        {
            UpdateProgress(p => { p.IsRunning = false; p.HasCompleted = true; p.Success = false; p.Phase = "Afbrudt"; p.Message = "Synkronisering afbrudt."; p.IsExporting = false; p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"); });
            throw;
        }
        catch (Exception ex)
        {
            UpdateProgress(p => { p.IsRunning = false; p.HasCompleted = true; p.Success = false; p.Phase = "Fejl"; p.Message = $"Synkronisering afbrudt ({ex.GetType().Name})."; p.IsExporting = false; p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"); });
            throw;
        }
        finally
        {
            UpdateProgress(p => { p.Workers = Array.Empty<string>(); ClearExportWorkers(p); p.QueuedFiles = 0; });
            await ReleaseRunAsync(control).ConfigureAwait(false);
        }
    }

    private static void MergeSkipped(SourceEntry source, ScrapeResult scraped)
    {
        source.SkipDetails = source.SkipDetails.Concat(scraped.UnavailableDetails.Select(item =>
            $"{item.Title} ({item.ItemId}): {(item.Classification == "drm" ? "DRM-beskyttelse" : "Intet tilgængeligt link")} · {item.Reason}"))
            .Distinct(StringComparer.Ordinal).ToList();
    }
}
