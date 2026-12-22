using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;

public sealed record DrtvLoginResult(
    bool Success,
    string Message,
    bool HasRefreshToken = false,
    string ExpiresUtc = "");

public class DrtvAdapter : IProgressAwareWebKildeAdapter
{
    private const string PlatformApi = "https://api.drtv-platform.dr.dk/api";
    private const string LoginBaseUrl = "https://login.dr.dk";
    private const string OidcAuthorizeEndpoint = "https://login.dr.dk/oidc/authorize";
    private const string OidcTokenEndpoint = "https://login.dr.dk/oidc/token";
    private const string LoginGraphQlEndpoint = "https://login.dr.dk/graphql";
    private const string OidcClientId = "283ba39a2cf31d3b81e922b8";
    private const string OidcRedirectUri = "https://www.dr.dk/drtv/callback";
    private const string OidcScope = "openid profile tracking roles offline_access";

    private const string CatalogParams = "device=web_browser&ff=idp%2Cldp%2Crpt&geoLocation=dk&isDeviceAbroad=false&lang=da&segments=drtv%2Coptedin";
    private const string VideoParams = "delivery=stream&device=web_browser&ff=idp%2Cldp%2Crpt&geoLocation=dk&lang=da";
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const int DefaultBatchSize = 120;
    private const int MaxBatchSize = 500;
    private const int MaxContainerCallsPerRun = int.MaxValue;
    private const int MaxListCallsPerRun = int.MaxValue;

    private static readonly string[] AllowedHosts = new[]
    {
        "dr.dk",
        ".dr.dk",
        ".akamaized.net",
        ".dr-massive.com",
        ".cloudfront.net",
    };

    private static readonly string[] VideoResolutions = new[]
    {
        "HD-1080",
        "HD-720",
        "SD",
    };

    private static readonly Regex SafeItemIdRegex = new Regex(
        @"^(?:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|\d+)$",
        RegexOptions.Compiled);

    private static readonly Regex DigitsOnlyRegex = new Regex(@"^\d+$", RegexOptions.Compiled);
    private static readonly Regex TxIdRegex = new Regex(@"/transactions/([^/?#]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly SemaphoreSlim _tokenLock = new SemaphoreSlim(1, 1);
    private string _lastConfigAccessToken = string.Empty;
    private string _lastConfigEmail = string.Empty;
    private string _lastConfigPassword = string.Empty;
    private string _runtimeAccountToken = string.Empty;
    private DateTime _runtimeTokenExpiresUtc = DateTime.MinValue;

    public string ProviderKey => "drtv";

    public bool CanHandle(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        if (SafeItemIdRegex.IsMatch(trimmed))
        {
            return true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        return host == "dr.dk" || host.EndsWith(".dr.dk", StringComparison.Ordinal);
    }

    public bool IsAllowedStreamHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.Port != 443)
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        return AllowedHosts.Any(allowed =>
            host == allowed || (allowed.StartsWith(".", StringComparison.Ordinal) && host.EndsWith(allowed, StringComparison.Ordinal)));
    }

    public async Task<DrtvLoginResult> ForceLoginAndSaveAsync(PluginConfiguration config, HttpClient http, CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var email = (config.DrtvEmail ?? string.Empty).Trim();
            var password = config.DrtvPassword ?? string.Empty;
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
            {
                const string msg = "Udfyld både DR e-mail/brugernavn og kodeord først.";
                config.DrtvLastLoginStatus = msg;
                TrySaveConfig();
                return new DrtvLoginResult(false, msg);
            }

            var loginRes = await LoginWithCredentialsLockedAsync(config, email, password, http, cancellationToken).ConfigureAwait(false);
            if (!loginRes.Success)
            {
                config.DrtvLastLoginStatus = loginRes.Message;
                TrySaveConfig();
            }

            return loginRes;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public async Task ClearTokensAndSaveAsync(PluginConfiguration config, CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _runtimeAccountToken = string.Empty;
            _runtimeTokenExpiresUtc = DateTime.MinValue;
            _lastConfigAccessToken = string.Empty;
            config.DrtvAccessToken = string.Empty;
            config.DrtvOidcAccessToken = string.Empty;
            config.DrtvOidcIdentityToken = string.Empty;
            config.DrtvRefreshToken = string.Empty;
            config.DrtvTokenExpiresUtc = string.Empty;
            config.DrtvLastLoginStatus = "Gemte tokens er ryddet.";
            TrySaveConfig();
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public Task<ScrapeResult> ScrapeItemsAsync(SourceEntry source, HttpClient http, CancellationToken cancellationToken) =>
        ScrapeItemsAsync(source, http, null, cancellationToken);

    public async Task<ScrapeResult> ScrapeItemsAsync(
        SourceEntry source,
        HttpClient http,
        Action<ScrapeProgressUpdate>? onProgress,
        CancellationToken cancellationToken,
        Action<MediaItemInfo>? onReady = null, IEnumerable<string>? knownIds = null,
        Action<int, string>? onWorker = null, SyncRunControl? control = null)
    {
        var result = new ScrapeResult();
        var cfg = Plugin.Instance?.Configuration;
        var targetLimit = source.MaxItems < 0 ? 0 : source.MaxItems;
        var batchSize = Math.Clamp(cfg?.PartialSyncBatchSize ?? DefaultBatchSize, 0, MaxBatchSize);
        var defaultDelay = TimeSpan.FromMinutes(Math.Clamp(cfg?.PartialSyncDelayMinutes > 0 ? cfg.PartialSyncDelayMinutes : 5, 1, 120));

        var contentFilter = NormalizeContentFilter(source.ContentFilter);
        var seriesCache = new Dictionary<string, SeriesMeta?>(StringComparer.OrdinalIgnoreCase);
        var seasonCache = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);

        onProgress?.Invoke(new ScrapeProgressUpdate("Henter liste og programmer...", 0, 0, string.Empty, 0, 0));

        result.CycleKey = JsonSerializer.Serialize(new
        {
            CatalogVersion = 7, Best = cfg?.PreferBestHls, Excluded = cfg?.ExcludedCategories, source.Url, source.ContentFilter, source.MaxItems, source.Provider, source.Name,
            OutputDirectory = cfg?.OutputDirectory, ServerBaseUrl = cfg?.ServerBaseUrl,
            UseDirectStreamUrls = cfg?.UseDirectStreamUrls, SeparateMoviesAndSeriesFolders = cfg?.SeparateMoviesAndSeriesFolders,
        });
        var resume = knownIds == null && string.Equals(source.SyncCycleKey, result.CycleKey, StringComparison.Ordinal);
        var processed = new HashSet<string>(resume ? source.SyncProcessedIds : new List<string>(), StringComparer.OrdinalIgnoreCase);
        if (knownIds != null) processed.UnionWith(knownIds);
        var validKeys = new HashSet<string>(resume ? source.SyncValidKeys : new List<string>(), StringComparer.Ordinal);
        var protectedKeys = new HashSet<string>(resume ? source.SyncProtectedKeys : new List<string>(), StringComparer.Ordinal);
        var confirmedUnavailable = new HashSet<string>(resume ? source.SyncConfirmedUnavailableKeys : new(), StringComparer.Ordinal);
        var failed = new HashSet<string>(resume ? source.SyncFailedIds : new List<string>(), StringComparer.OrdinalIgnoreCase);
        var drmIds = new HashSet<string>(resume ? source.SyncDrmIds : new(), StringComparer.OrdinalIgnoreCase);
        var unavailableIds = new HashSet<string>(resume ? source.SyncUnavailableIds : new(), StringComparer.OrdinalIgnoreCase);
        var filtered = new HashSet<string>(resume ? source.SyncFilteredIds : new List<string>(), StringComparer.OrdinalIgnoreCase);
        result.CatalogWarning = resume ? source.SyncCatalogWarning : "";
        result.HasOnlyRetiredListWarnings = resume && source.SyncHasOnlyRetiredListWarnings;
        result.HasUncertainErrors = resume && source.SyncHadUncertainErrors;
        var pending = System.Threading.Channels.Channel.CreateUnbounded<DiscoveredItem>();
        var found = 0;
        var queued = 0;
        var budget = knownIds == null && batchSize > 0 ? batchSize : int.MaxValue;
        var alreadyProcessed = new HashSet<string>(processed, StringComparer.OrdinalIgnoreCase);
        // Recount old outcomes only as their IDs reappear in this inventory.
        var oldValid = new HashSet<string>(validKeys, StringComparer.OrdinalIgnoreCase);
        var oldFailed = new HashSet<string>(failed, StringComparer.OrdinalIgnoreCase);
        var oldFiltered = new HashSet<string>(filtered, StringComparer.OrdinalIgnoreCase);
        var oldDrm = new HashSet<string>(drmIds, StringComparer.OrdinalIgnoreCase);
        var oldUnavailable = new HashSet<string>(unavailableIds, StringComparer.OrdinalIgnoreCase);
        int good = 0, bad = 0, skipped = 0, unknown = 0, drmCount = 0, missingCount = 0;
        void RecordFailure(string id, string message)
        {
            if (failed.Add(id)) Interlocked.Increment(ref bad);
            result.InvalidDetails.Add(message);
        }
        var processedInRound = 0;
        var catalogKnown = false;
        var roundBudget = 0;
        const string newsPath = "/kategorier/nyhederogdebat";
        var directNews = Uri.TryCreate(source.Url.Trim(), UriKind.Absolute, out var address)
            && NormalizeDrPagePath(address).Equals(newsPath, StringComparison.OrdinalIgnoreCase);
        var cached = resume && !string.IsNullOrWhiteSpace(source.SyncCatalogJson);
        var excludedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!cached && cfg != null)
        {
            foreach (var category in cfg.ExcludedCategories.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!ValidCategory(category)) throw new InvalidOperationException("Ugyldig DR-kategori");
                var skip = await DiscoverItemsAsync("https://www.dr.dk/drtv/kategorier/" + category, int.MaxValue,
                    "auto", new(StringComparer.OrdinalIgnoreCase), http, null, cancellationToken, control: control).ConfigureAwait(false);
                if (skip.RateLimited || !string.IsNullOrEmpty(skip.Error) || skip.Items.Count == 0)
                {
                    result.AbortExport = true;
                    result.ErrorMessage = $"Kunne ikke kontrollere fravalgt kategori {category}. Biblioteket er bevaret.";
                    return result;
                }
                excludedIds.UnionWith(skip.Items.Select(x => x.Id));
            }
        }
        // A provider throttle/auth failure stops new admissions without
        // aborting already-admitted checks. In-flight checks may return a
        // longer Retry-After, which must be honored.
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var admissionToken = admission.Token;
        var resultLock = new object();
        Task admissionCancellation = Task.CompletedTask;
        void HaltAdmissions()
        {
            if (!admissionToken.IsCancellationRequested)
                admissionCancellation = admission.CancelAsync();
        }

        void RememberThrottle(string message, TimeSpan? wait)
        {
            lock (resultLock)
            {
                var delay = wait ?? defaultDelay;
                if (!result.RecommendedRetryDelay.HasValue || delay > result.RecommendedRetryDelay.Value)
                    result.RecommendedRetryDelay = delay;
                result.IsPartial = true;
                if (!result.AbortExport)
                    result.ErrorMessage = $"{message} – delvis synkronisering gemt.";
                HaltAdmissions();
            }
        }

        async Task<HashSet<string>?> NewsAsync()
        {
            if (directNews || cached) return null;
            try
            {
                var news = await DiscoverItemsAsync("https://www.dr.dk/drtv" + newsPath, int.MaxValue, "auto",
                    new(StringComparer.OrdinalIgnoreCase), http, null, admissionToken, control: control).ConfigureAwait(false);
                if (news.RateLimited)
                {
                    RememberThrottle(news.Error ?? "DR begrænser kategoriopslag", news.RetryAfter);
                    return null;
                }
                if (!string.IsNullOrEmpty(news.Error)) return null;
                return news.Items.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && admissionToken.IsCancellationRequested) { return null; }
            catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        }

        void Enqueue(DiscoveredItem candidate)
        {
            if (excludedIds.Contains(candidate.Id)) return;
            Interlocked.Increment(ref found);
            if (alreadyProcessed.Contains(candidate.Id))
            {
                if (oldValid.Contains($"{ProviderKey}:{candidate.Id}")) Interlocked.Increment(ref good);
                else if (oldDrm.Contains(candidate.Id)) Interlocked.Increment(ref drmCount);
                else if (oldUnavailable.Contains(candidate.Id)) Interlocked.Increment(ref missingCount);
                else if (oldFailed.Contains(candidate.Id)) Interlocked.Increment(ref bad);
                else if (oldFiltered.Contains(candidate.Id)) Interlocked.Increment(ref skipped);
                else Interlocked.Increment(ref unknown);
                return;
            }
            if (!admissionToken.IsCancellationRequested && queued < budget)
            {
                queued++;
                pending.Writer.TryWrite(candidate);
            }
        }
        void SaveCheckpoint()
        {
            result.CatalogValid = good;
            result.CatalogFiltered = skipped;
            result.CatalogFailed = bad;
            result.CatalogUnclassified = unknown;
            result.FailedIds = failed.ToList();
            result.DrmIds = drmIds.ToList();
            result.UnavailableIds = unavailableIds.ToList();
            result.CatalogDrm = drmCount;
            result.CatalogMissingLink = missingCount;
            result.FilteredIds = filtered.ToList();
            result.ProcessedIds = processed.ToList();
            result.ValidKeys = validKeys.ToList();
            result.ProtectedKeys = protectedKeys.ToList();
            result.ConfirmedUnavailableKeys = confirmedUnavailable.ToList();
        }

        var progressLock = new object();
        void Publish(ScrapeProgressUpdate update) { lock (progressLock) onProgress?.Invoke(update); }
        void Report(ScrapeProgressUpdate update) => Publish(update with
        {
            CatalogFound = Volatile.Read(ref found),
            CatalogProcessed = good + bad + skipped + unknown + drmCount + missingCount,
            CatalogUnavailable = drmCount + missingCount,
            CatalogDrm = drmCount,
            CatalogMissingLink = missingCount,
            CatalogWarning = result.CatalogWarning,
            CatalogValid = good,
            CatalogFailed = bad,
            CatalogFiltered = skipped,
            CatalogUnclassified = unknown,
            CatalogTotalKnown = catalogKnown,
        });
        Report(new ScrapeProgressUpdate(cached ? "Fortsætter fra gemt katalog" : "Henter katalog og kontrollerer titler...", 0, 0, string.Empty, 0, 0));
        var useDirect = cfg?.UseDirectStreamUrls ?? true;
        var workers = cfg?.EffectiveWorkerCount() ?? 2;
        var seriesByWorker = Enumerable.Range(0, workers).Select(_ => new Dictionary<string, SeriesMeta?>(seriesCache, StringComparer.OrdinalIgnoreCase)).ToArray();
        var seasonsByWorker = Enumerable.Range(0, workers).Select(_ => new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase)).ToArray();
        async Task<(MediaItemInfo? Item, StreamResolution? Stream, Exception? Error)> CheckAsync(DiscoveredItem candidate, int slot)
        {
            using var unit = await SyncRunControl.EnterAsync(control, admissionToken).ConfigureAwait(false);
            admissionToken.ThrowIfCancellationRequested();
            try
            {
                onWorker?.Invoke(slot, "Metadata · henter programdata · " + candidate.Id);
                var metadata = await FetchItemMetadataAsync(candidate, seriesByWorker[slot], seasonsByWorker[slot], http, cancellationToken, phase => onWorker?.Invoke(slot, phase)).ConfigureAwait(false);
                if (metadata == null || !MatchesContentFilter(metadata.Kind, contentFilter)) return (metadata, null, null);
                onWorker?.Invoke(slot, "Stream · kontrollerer link og DRM · " + metadata.Title);
                var resolved = await ResolveStreamAsync(candidate.Id, http, cancellationToken).ConfigureAwait(false);
                if (resolved.Success && cfg?.PreferBestHls == true && !string.IsNullOrWhiteSpace(cfg.ServerBaseUrl))
                {
                    onWorker?.Invoke(slot, "Kvalitet · læser HLS-varianter · " + metadata.Title);
                    var best = await BestHls.ReadAsync(resolved.StreamUrl, http, IsAllowedStreamHost, cancellationToken).ConfigureAwait(false);
                    if (best != null) { metadata.Height = best.Height; metadata.Kbps = best.Kbps; }
                }
                return (metadata, resolved, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return (null, null, ex is OperationCanceledException ? new SourceRateLimitException("DR-opslag fik timeout", defaultDelay, ex) : ex);
            }
            finally { onWorker?.Invoke(slot, string.Empty); }
        }
        var newsTask = NewsAsync();
        void PublishOutcome(
            DiscoveredItem entry, (MediaItemInfo? Item, StreamResolution? Stream, Exception? Error) check, HashSet<string>? news)
        {
        try
        {
            Report(new ScrapeProgressUpdate(
                "Henter metadata...",
                processedInRound,
                roundBudget,
                entry.Id,
                result.ValidItems.Count,
                result.InvalidDetails.Count));

            if (check.Error != null) throw check.Error;
            var item = check.Item;
            if (item == null)
            {
                protectedKeys.Add($"{ProviderKey}:{entry.Id}");
                processed.Add(entry.Id);
                var err = $"DR-titel ({entry.Id}): Mangler metadata";
                RecordFailure(entry.Id, err);
                Report(new ScrapeProgressUpdate("Sprang over manglende metadata", processedInRound, roundBudget, entry.Id, result.ValidItems.Count, result.InvalidDetails.Count, err));
                return;
            }

            if (!MatchesContentFilter(item.Kind, contentFilter))
            {
                processed.Add(entry.Id);
                if (filtered.Add(entry.Id)) Interlocked.Increment(ref skipped);
                return;
            }

            var displayTitle = FormatDisplayTitle(item);
            Report(new ScrapeProgressUpdate(
                $"Tjekker stream: {displayTitle}",
                processedInRound,
                roundBudget,
                displayTitle,
                result.ValidItems.Count,
                result.InvalidDetails.Count));

            var stream = check.Stream!;
            if (!stream.Success)
            {
                processed.Add(entry.Id);
                if (!stream.IsConfirmedUnavailable)
                {
                    protectedKeys.Add($"{ProviderKey}:{entry.Id}");
                }
                else confirmedUnavailable.Add($"{ProviderKey}:{entry.Id}");
                var err = $"{displayTitle} ({entry.Id}): {stream.Error}";
                if (stream.UnavailableKind != StreamUnavailableKind.None)
                {
                    var drm = stream.UnavailableKind == StreamUnavailableKind.Drm;
                    if (drm)
                    {
                        if (drmIds.Add(entry.Id)) Interlocked.Increment(ref drmCount);
                    }
                    else if (unavailableIds.Add(entry.Id)) Interlocked.Increment(ref missingCount);
                    result.UnavailableDetails.Add(new UnavailableItemDetail(entry.Id, displayTitle, drm ? "drm" : "missing-link", stream.Error));
                    Report(new ScrapeProgressUpdate($"Ikke afspillelig: {displayTitle}", processedInRound, roundBudget, displayTitle, result.ValidItems.Count, result.InvalidDetails.Count, LatestSkipped: err));
                }
                else
                {
                    RecordFailure(entry.Id, err);
                    Report(new ScrapeProgressUpdate($"Fejl: {displayTitle}", processedInRound, roundBudget, displayTitle, result.ValidItems.Count, result.InvalidDetails.Count, err));
                }
                return;
            }

            if (!IsAllowedStreamHost(stream.StreamUrl))
            {
                protectedKeys.Add($"{ProviderKey}:{entry.Id}");
                processed.Add(entry.Id);
                var err = $"{displayTitle} ({entry.Id}): Stream-vært ikke på tilladt liste";
                RecordFailure(entry.Id, err);
                Report(new ScrapeProgressUpdate($"Afvist vært: {displayTitle}", processedInRound, roundBudget, displayTitle, result.ValidItems.Count, result.InvalidDetails.Count, err));
                return;
            }

            item.SubtitleUrl = stream.SubtitleUrl;
            item.SubtitleLanguage = "da";
            item.DirectStreamUrl = stream.StreamUrl;
            item.UseRedirectEndpoint = !useDirect;

            item.IsNews = cached ? entry.IsNews : directNews ? true : news?.Contains(entry.Id);
            onReady?.Invoke(item);
            result.ValidItems.Add(item);
            processed.Add(entry.Id);
            validKeys.Add($"{item.Provider}:{item.ItemId}");
            Interlocked.Increment(ref good);
            Report(new ScrapeProgressUpdate(
                $"Klar: {displayTitle}",
                processedInRound,
                roundBudget,
                displayTitle,
                result.ValidItems.Count,
                result.InvalidDetails.Count));
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            processed.Add(entry.Id);
            // The metadata endpoint alone doesn't prove the video is gone.
            protectedKeys.Add($"{ProviderKey}:{entry.Id}");
            RecordFailure(entry.Id, $"DR-titel ({entry.Id}): Metadata ikke tilgængelige (HTTP {(int)ex.StatusCode!.Value})");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            processed.Add(entry.Id);
            protectedKeys.Add($"{ProviderKey}:{entry.Id}");
            var err = $"DR-titel ({entry.Id}): {(ex is HttpRequestException request && request.StatusCode is { } status ? $"DR-opslag fejlede (HTTP {(int)status})" : $"DR-opslag fejlede ({ex.GetType().Name})")}";
            RecordFailure(entry.Id, err);
            Report(new ScrapeProgressUpdate("Fejl ved opslag", processedInRound, roundBudget, entry.Id, result.ValidItems.Count, result.InvalidDetails.Count, err));
        }
        }

        async Task ConsumeSlotAsync(int slot)
        {
            try
            {
                while (await pending.Reader.WaitToReadAsync(admissionToken).ConfigureAwait(false))
                {
                    if (!pending.Reader.TryRead(out var entry)) continue;
                    admissionToken.ThrowIfCancellationRequested();
                    var check = await CheckAsync(entry, slot).ConfigureAwait(false);
                    if (check.Error is SourceRateLimitException rate)
                    {
                        RememberThrottle(rate.Message, rate.RetryAfter);
                        lock (resultLock)
                            Report(new ScrapeProgressUpdate("Kilde begrænset – venter på partial sync", processedInRound,
                                roundBudget, entry.Id, result.ValidItems.Count, result.InvalidDetails.Count, rate.Message));
                        return;
                    }
                    if (check.Stream?.IsAuthError == true)
                    {
                        lock (resultLock)
                        {
                            if (!result.AbortExport)
                            {
                                result.AbortExport = true;
                                result.ErrorMessage = check.Stream.Error;
                                var title = check.Item is { } item ? FormatDisplayTitle(item) : entry.Id;
                                RecordFailure(entry.Id, $"{title} ({entry.Id}): {check.Stream.Error}");
                                HaltAdmissions();
                                Report(new ScrapeProgressUpdate("Login-fejl", processedInRound, roundBudget, title,
                                    result.ValidItems.Count, result.InvalidDetails.Count, check.Stream.Error));
                            }
                        }
                        return;
                    }

                    var news = await newsTask.WaitAsync(admissionToken).ConfigureAwait(false);
                    // Publishing a result is also a unit: an already-drained pause
                    // must not change counters or enqueue more exports.
                    using var publishUnit = await SyncRunControl.EnterAsync(control, admissionToken).ConfigureAwait(false);
                    lock (resultLock)
                    {
                        if (admissionToken.IsCancellationRequested) return;
                        processedInRound++;
                        roundBudget = Math.Min(Volatile.Read(ref found), budget);
                        PublishOutcome(entry, check, news);
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && admissionToken.IsCancellationRequested)
            {
                // A halted pipeline must not claim queued/admitted-but-unpublished
                // titles as processed. They may be retried from the checkpoint.
            }
            catch
            {
                lock (resultLock) HaltAdmissions();
                throw;
            }
        }

        var consumer = Task.WhenAll(Enumerable.Range(0, workers).Select(ConsumeSlotAsync));
        DiscoveryOutcome discoveryOutcome;
        try
        {
            if (resume && !string.IsNullOrWhiteSpace(source.SyncCatalogJson))
            {
                var snapshot = JsonSerializer.Deserialize<List<DiscoveredItem>>(source.SyncCatalogJson)
                    ?? throw new InvalidOperationException("Ugyldigt katalog-checkpoint");
                foreach (var entry in snapshot) Enqueue(entry);
                discoveryOutcome = new DiscoveryOutcome(snapshot, false, null, null);
            }
            else
            {
                var categories = Categories(source.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
                discoveryOutcome = await DiscoverItemsAsync(
                    source.Url.Trim(),
                    targetLimit > 0 ? targetLimit : int.MaxValue,
                    contentFilter,
                    seriesCache,
                    http,
                    (phase, count) => Publish(new ScrapeProgressUpdate(phase, 0, 0, string.Empty, 0, 0, CatalogFound: count)),
                    admissionToken, Enqueue, categories, control).ConfigureAwait(false);
                if (discoveryOutcome.RateLimited)
                    RememberThrottle(discoveryOutcome.Error ?? "DR begrænser katalogopslag", discoveryOutcome.RetryAfter);
                if (!discoveryOutcome.RateLimited && !result.HasUncertainErrors && string.IsNullOrEmpty(discoveryOutcome.Error))
                    source.FoundCategories = categories.OrderBy(x => x).ToList();
                else source.FoundCategories = source.FoundCategories.Union(categories).OrderBy(x => x).ToList();
            }

        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && admissionToken.IsCancellationRequested)
        {
            // Discovery stopped before the complete inventory was collected:
            // never cache this as complete or allow unseen entries to be pruned.
            discoveryOutcome = new DiscoveryOutcome(new(), true, null, null);
        }
        finally
        {
            pending.Writer.TryComplete();
            try { await consumer.ConfigureAwait(false); }
            finally
            {
                try { await newsTask.ConfigureAwait(false); }
                finally { await admissionCancellation.ConfigureAwait(false); }
            }
        }
        result.DiscoveredTotal = Volatile.Read(ref found);
        if (result.AbortExport) { SaveCheckpoint(); return result; }
        var excludedCount = discoveryOutcome.Items.RemoveAll(x => excludedIds.Contains(x.Id));
        var newsIds = await newsTask.ConfigureAwait(false);
        if (!cached)
        {
            foreach (var candidate in discoveryOutcome.Items)
                candidate.IsNews = directNews ? true : newsIds?.Contains(candidate.Id);
        }
        // Reuse even incomplete inventories within a run, but keep the no-prune flag.
        if (!discoveryOutcome.RateLimited && discoveryOutcome.Items.Count > 0)
            result.CatalogJson = cached ? source.SyncCatalogJson : JsonSerializer.Serialize(discoveryOutcome.Items);

        if (!string.IsNullOrEmpty(discoveryOutcome.Error) && !discoveryOutcome.RateLimited)
        {
            result.HasUncertainErrors = true;
            result.CatalogWarning = discoveryOutcome.Error;
            result.HasOnlyRetiredListWarnings = discoveryOutcome.HasOnlyRetiredLists;
        }
        var discovered = discoveryOutcome.Items;
        if (!discoveryOutcome.RateLimited && !result.HasUncertainErrors && string.IsNullOrEmpty(discoveryOutcome.Error))
        {
            var discoveredKeys = discovered.Select(x => $"{ProviderKey}:{x.Id}").ToHashSet(StringComparer.Ordinal);
            validKeys.IntersectWith(discoveredKeys);
            protectedKeys.IntersectWith(discoveredKeys);
        }
        result.DiscoveredTotal = Volatile.Read(ref found);
        catalogKnown = !discoveryOutcome.RateLimited && !result.HasUncertainErrors && string.IsNullOrEmpty(discoveryOutcome.Error);

        if (result.IsPartial) { SaveCheckpoint(); return result; }
        if (discovered.Count == 0 && excludedCount == 0)
        {
            if (discoveryOutcome.RateLimited)
            {
                result.IsPartial = true;
                result.RecommendedRetryDelay = discoveryOutcome.RetryAfter ?? defaultDelay;
                result.ErrorMessage = discoveryOutcome.Error ?? "Kilden begrænsede katalogopslag; partial sync planlagt.";
                result.InvalidDetails.Add(result.ErrorMessage);
                Report(new ScrapeProgressUpdate("Kilde begrænset (partial sync)", 0, 0, string.Empty, 0, 1, result.ErrorMessage));
                SaveCheckpoint();
                return result;
            }

            var emptyMsg = discoveryOutcome.Error ?? $"Fandt ingen matchende DR TV-titler ({contentFilter}) ud fra: {source.Url}";
            result.HasUncertainErrors = true;
            result.CatalogWarning = emptyMsg;
            result.ErrorMessage = emptyMsg;
            Report(new ScrapeProgressUpdate("Ingen titler fundet", 0, 0, string.Empty, 0, 1, emptyMsg));
            return result;
        }
        if (discovered.Any(x => !processed.Contains(x.Id)))
        {
            result.IsPartial = true;
            result.RecommendedRetryDelay = TimeSpan.Zero;
        }

        if (discoveryOutcome.RateLimited)
        {
            result.IsPartial = true;
            result.RecommendedRetryDelay = discoveryOutcome.RetryAfter ?? defaultDelay;
            result.ErrorMessage = discoveryOutcome.Error ?? "Kataloget blev delvist hentet pga. kildebegrænsning; partial sync planlagt.";
        }

        SaveCheckpoint();
        Report(new ScrapeProgressUpdate("Kontrol af batch afsluttet", processedInRound, roundBudget, string.Empty, result.ValidItems.Count, result.InvalidDetails.Count));
        return result;
    }

    public async Task<StreamResolution> ResolveStreamAsync(string itemId, HttpClient http, CancellationToken cancellationToken)
    {
        if (!SafeItemIdRegex.IsMatch(itemId))
        {
            return StreamResolution.Fail("Ugyldigt DR TV itemId");
        }

        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            return StreamResolution.AuthFail("Plugin-konfiguration ikke tilgængelig.");
        }

        var hasCreds = !string.IsNullOrWhiteSpace(config.DrtvEmail) && !string.IsNullOrEmpty(config.DrtvPassword);
        var hasRefresh = !string.IsNullOrWhiteSpace(config.DrtvRefreshToken);
        var hasAccess = !string.IsNullOrWhiteSpace(CleanBearerToken(config.DrtvAccessToken));

        if (!hasCreds && !hasRefresh && !hasAccess)
        {
            var anonAttempt = await FetchVideosEndpointAsync(itemId, token: null, isAccountEndpoint: false, http, cancellationToken).ConfigureAwait(false);
            if (anonAttempt.Success)
            {
                return anonAttempt;
            }

            if (!anonAttempt.IsAuthError) return anonAttempt;

            return StreamResolution.AuthFail(
                "Mangler DR TV-login i plugin-indstillingerne. Indtast din DR e-mail og kodeord og tryk Gem og test DR-login.");
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var tokenOutcome = await EnsureUserAccountTokenAsync(config, http, forceRefresh: attempt == 1, cancellationToken).ConfigureAwait(false);
            if (!tokenOutcome.Success || string.IsNullOrWhiteSpace(tokenOutcome.Token))
            {
                return StreamResolution.AuthFail(
                    string.IsNullOrWhiteSpace(tokenOutcome.Error)
                        ? "Kunne ikke logge ind på DR TV."
                        : tokenOutcome.Error);
            }

            var res = await FetchVideosEndpointAsync(itemId, tokenOutcome.Token, isAccountEndpoint: true, http, cancellationToken).ConfigureAwait(false);
            if (res.IsAuthError && attempt == 0 && (hasRefresh || hasCreds))
            {
                continue;
            }

            return res;
        }

        return StreamResolution.AuthFail("DR TV afviste login-tokenet. Tjek DR e-mail og kodeord i indstillingerne.");
    }

    private async Task<TokenOutcome> EnsureUserAccountTokenAsync(
        PluginConfiguration config,
        HttpClient http,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var email = (config.DrtvEmail ?? string.Empty).Trim();
            var password = config.DrtvPassword ?? string.Empty;
            var configuredAccess = CleanBearerToken(config.DrtvAccessToken);

            var credsChanged = !string.Equals(email, _lastConfigEmail, StringComparison.Ordinal) ||
                               !string.Equals(password, _lastConfigPassword, StringComparison.Ordinal);

            if (!string.Equals(configuredAccess, _lastConfigAccessToken, StringComparison.Ordinal))
            {
                _lastConfigAccessToken = configuredAccess;
                _runtimeAccountToken = configuredAccess;
                _runtimeTokenExpiresUtc = ResolveTokenExpiryUtc(configuredAccess, config.DrtvTokenExpiresUtc);
            }

            if (credsChanged)
            {
                _lastConfigEmail = email;
                _lastConfigPassword = password;
            }

            if (!forceRefresh &&
                !string.IsNullOrWhiteSpace(_runtimeAccountToken) &&
                DateTime.UtcNow < _runtimeTokenExpiresUtc)
            {
                return TokenOutcome.Ok(_runtimeAccountToken);
            }

            string? lastError = null;

            if (!string.IsNullOrWhiteSpace(config.DrtvRefreshToken))
            {
                var refreshOutcome = await TryRefreshAndExchangeLockedAsync(config, http, cancellationToken).ConfigureAwait(false);
                if (refreshOutcome.Success && !string.IsNullOrWhiteSpace(refreshOutcome.Token))
                {
                    return refreshOutcome;
                }

                lastError = refreshOutcome.Error;
            }

            if (!string.IsNullOrWhiteSpace(email) && !string.IsNullOrEmpty(password))
            {
                var loginRes = await LoginWithCredentialsLockedAsync(config, email, password, http, cancellationToken).ConfigureAwait(false);
                if (loginRes.Success && !string.IsNullOrWhiteSpace(_runtimeAccountToken))
                {
                    return TokenOutcome.Ok(_runtimeAccountToken);
                }

                config.DrtvLastLoginStatus = loginRes.Message;
                TrySaveConfig();
                return TokenOutcome.Fail(loginRes.Message);
            }

            if (forceRefresh)
            {
                return TokenOutcome.Fail(lastError ?? "DR TV-tokenet er udløbet. Indtast DR e-mail og kodeord i indstillingerne.");
            }

            if (!string.IsNullOrWhiteSpace(_runtimeAccountToken))
            {
                return TokenOutcome.Ok(_runtimeAccountToken);
            }

            return TokenOutcome.Fail(lastError ?? "Mangler gyldigt DR TV-login.");
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<TokenOutcome> TryRefreshAndExchangeLockedAsync(
        PluginConfiguration config,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        var refreshToken = (config.DrtvRefreshToken ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return TokenOutcome.Fail("Ingen refresh_token gemt.");
        }

        try
        {
            var form = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("grant_type", "refresh_token"),
                new KeyValuePair<string, string>("client_id", OidcClientId),
                new KeyValuePair<string, string>("refresh_token", refreshToken),
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, OidcTokenEndpoint)
            {
                Content = new FormUrlEncodedContent(form),
            };
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation("Origin", "https://www.dr.dk");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.dr.dk/");

            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            var raw = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return TokenOutcome.Fail($"Token-fornyelse fejlede (HTTP {(int)resp.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var newOidcAccess = GetString(root, "access_token");
            var newOidcId = GetString(root, "id_token");
            var newRefresh = GetString(root, "refresh_token");

            if (string.IsNullOrWhiteSpace(newOidcAccess))
            {
                return TokenOutcome.Fail("Mangler access_token i DR's refresh-svar.");
            }

            var effectiveIdToken = !string.IsNullOrWhiteSpace(newOidcId)
                ? newOidcId
                : (config.DrtvOidcIdentityToken ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(effectiveIdToken))
            {
                return TokenOutcome.Fail("Mangler id_token til udveksling efter refresh.");
            }

            var exchange = await ExchangeOidcForAccountTokenAsync(newOidcAccess, effectiveIdToken, http, cancellationToken).ConfigureAwait(false);
            if (!exchange.Success || string.IsNullOrWhiteSpace(exchange.Token))
            {
                return TokenOutcome.Fail(exchange.Error ?? "Kunne ikke udveksle fornyet DR-token.");
            }

            var effectiveRefresh = !string.IsNullOrWhiteSpace(newRefresh) ? newRefresh.Trim() : refreshToken;
            var expiresUtc = ResolveTokenExpiryUtc(exchange.Token, string.Empty);
            PersistTokensLocked(config, exchange.Token, newOidcAccess, effectiveIdToken, effectiveRefresh, expiresUtc, "Fornyet automatisk via refresh_token.");
            return TokenOutcome.Ok(exchange.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return TokenOutcome.Fail($"Refresh-fejl: {ex.Message}");
        }
    }

    private async Task<DrtvLoginResult> LoginWithCredentialsLockedAsync(
        PluginConfiguration config,
        string email,
        string password,
        HttpClient apiHttp,
        CancellationToken cancellationToken)
    {
        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            CookieContainer = cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All,
        };
        using var loginClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(25),
        };

        var codeVerifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var codeChallenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        var nonce = Guid.NewGuid().ToString();
        var stateString = Guid.NewGuid().ToString();
        var stateJson = JsonSerializer.Serialize(new
        {
            logonRedirectPath = "/",
            optout = true,
            stateString,
        });

        var authorizeUrl = $"{OidcAuthorizeEndpoint}" +
            $"?client_id={Uri.EscapeDataString(OidcClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(OidcRedirectUri)}" +
            "&response_type=code" +
            $"&scope={Uri.EscapeDataString(OidcScope)}" +
            $"&state={Uri.EscapeDataString(stateJson)}" +
            $"&nonce={Uri.EscapeDataString(nonce)}" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            "&code_challenge_method=S256";

        var initStep = await FollowUntilTransactionOrCallbackAsync(loginClient, authorizeUrl, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(initStep.CallbackUrl))
        {
            var cbErr = ExtractCallbackError(initStep.CallbackUrl);
            return new DrtvLoginResult(false, cbErr ?? "DR afviste OIDC-start (uventet callback).");
        }

        if (string.IsNullOrWhiteSpace(initStep.TransactionId))
        {
            return new DrtvLoginResult(false, initStep.Error ?? "Kunne ikke åbne DR-login-session (/transactions/...).");
        }

        var txId = initStep.TransactionId;
        var referer = $"{LoginBaseUrl}/transactions/{Uri.EscapeDataString(txId)}";

        const string identifyQuery =
            "mutation Identify($input: IdentificationInput!) {" +
            "  identify(input: $input) {" +
            "    __typename" +
            "    ... on Node { id }" +
            "    ... on Error { code message }" +
            "  }" +
            "}";

        var identResp = await SendGraphQlAsync(
            loginClient,
            identifyQuery,
            new { input = new { transaction = txId, email } },
            referer,
            cancellationToken).ConfigureAwait(false);

        if (!identResp.Success)
        {
            return new DrtvLoginResult(false, identResp.Error ?? "Fejl ved DR e-mail-verifikation.");
        }

        var identNode = identResp.DataObject.TryGetProperty("identify", out var idEl) && idEl.ValueKind == JsonValueKind.Object
            ? idEl
            : default;
        if (identNode.ValueKind != JsonValueKind.Object)
        {
            return new DrtvLoginResult(false, "Uventet svar fra DR ved identify.");
        }

        var identType = GetString(identNode, "__typename") ?? string.Empty;
        if (string.Equals(identType, "Error", StringComparison.OrdinalIgnoreCase))
        {
            var code = GetString(identNode, "code");
            var msg = GetString(identNode, "message");
            return new DrtvLoginResult(false, $"DR afviste e-mail ({code}): {msg}");
        }

        if (string.Equals(identType, "UnrecognizedAuthenticationTransaction", StringComparison.OrdinalIgnoreCase))
        {
            return new DrtvLoginResult(false, "DR fandt ingen konto med denne e-mailadresse.");
        }

        if (string.Equals(identType, "UnverifiedAuthenticationTransaction", StringComparison.OrdinalIgnoreCase))
        {
            return new DrtvLoginResult(false, "DR-kontoen er ikke e-mail-bekræftet endnu.");
        }

        var updatedTxId = GetString(identNode, "id");
        if (!string.IsNullOrWhiteSpace(updatedTxId))
        {
            txId = updatedTxId;
            referer = $"{LoginBaseUrl}/transactions/{Uri.EscapeDataString(txId)}";
        }

        const string authQuery =
            "mutation Authenticate($input: AuthenticationInput!) {" +
            "  authenticate(input: $input) {" +
            "    __typename" +
            "    ... on Node { id }" +
            "    ... on Error { code message }" +
            "    ... on AuthenticatedAuthenticationTransaction { id href }" +
            "  }" +
            "}";

        var authResp = await SendGraphQlAsync(
            loginClient,
            authQuery,
            new { input = new { transaction = txId, password } },
            referer,
            cancellationToken).ConfigureAwait(false);

        if (!authResp.Success)
        {
            return new DrtvLoginResult(false, authResp.Error ?? "Fejl ved DR kodeord-verifikation.");
        }

        var authNode = authResp.DataObject.TryGetProperty("authenticate", out var auEl) && auEl.ValueKind == JsonValueKind.Object
            ? auEl
            : default;
        if (authNode.ValueKind != JsonValueKind.Object)
        {
            return new DrtvLoginResult(false, "Uventet svar fra DR ved authenticate.");
        }

        var authType = GetString(authNode, "__typename") ?? string.Empty;
        if (string.Equals(authType, "Error", StringComparison.OrdinalIgnoreCase))
        {
            var code = GetString(authNode, "code");
            var msg = GetString(authNode, "message");
            return new DrtvLoginResult(false, $"DR afviste login ({code}): {msg}");
        }

        if (string.Equals(authType, "UnauthenticatedAuthenticationTransaction", StringComparison.OrdinalIgnoreCase))
        {
            return new DrtvLoginResult(false, "Forkert kodeord til DR-kontoen.");
        }

        if (!string.Equals(authType, "AuthenticatedAuthenticationTransaction", StringComparison.OrdinalIgnoreCase))
        {
            return new DrtvLoginResult(false, $"DR krævede et ekstra trin efter kodeord ({authType}).");
        }

        var authHref = GetString(authNode, "href");
        if (string.IsNullOrWhiteSpace(authHref))
        {
            return new DrtvLoginResult(false, "DR returnerede intet fortsættelseslink (href) efter login.");
        }

        var resolvedHref = Uri.TryCreate(new Uri(LoginBaseUrl), authHref, out var absHref)
            ? absHref.ToString()
            : authHref;

        var finishStep = await FollowUntilTransactionOrCallbackAsync(loginClient, resolvedHref, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(finishStep.CallbackUrl))
        {
            return new DrtvLoginResult(false, finishStep.Error ?? "Kunne ikke modtage authorization code fra login.dr.dk.");
        }

        var callbackErr = ExtractCallbackError(finishStep.CallbackUrl);
        if (!string.IsNullOrWhiteSpace(callbackErr))
        {
            return new DrtvLoginResult(false, callbackErr);
        }

        var callbackParams = ParseQueryFromUrl(finishStep.CallbackUrl);
        if (!callbackParams.TryGetValue("code", out var authCode) || string.IsNullOrWhiteSpace(authCode))
        {
            return new DrtvLoginResult(false, "Callback fra DR manglede authorization code.");
        }

        if (callbackParams.TryGetValue("state", out var returnedState) && !string.IsNullOrWhiteSpace(returnedState))
        {
            try
            {
                using var stDoc = JsonDocument.Parse(returnedState);
                var retStateStr = GetString(stDoc.RootElement, "stateString");
                if (!string.IsNullOrWhiteSpace(retStateStr) &&
                    !string.Equals(retStateStr, stateString, StringComparison.Ordinal))
                {
                    return new DrtvLoginResult(false, "OIDC state-kontrol fejlede under DR-login.");
                }
            }
            catch
            {
                // Ignorér JSON-formatvariation i state-feltet
            }
        }

        var tokenForm = new List<KeyValuePair<string, string>>
        {
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("client_id", OidcClientId),
            new KeyValuePair<string, string>("code", authCode),
            new KeyValuePair<string, string>("redirect_uri", OidcRedirectUri),
            new KeyValuePair<string, string>("code_verifier", codeVerifier),
        };

        using var tokReq = new HttpRequestMessage(HttpMethod.Post, OidcTokenEndpoint)
        {
            Content = new FormUrlEncodedContent(tokenForm),
        };
        tokReq.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        tokReq.Headers.TryAddWithoutValidation("Accept", "application/json");
        tokReq.Headers.TryAddWithoutValidation("Origin", "https://www.dr.dk");
        tokReq.Headers.TryAddWithoutValidation("Referer", "https://www.dr.dk/");

        using var tokResp = await apiHttp.SendAsync(tokReq, cancellationToken).ConfigureAwait(false);
        var tokRaw = await tokResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!tokResp.IsSuccessStatusCode)
        {
            return new DrtvLoginResult(false, $"OIDC token-kald fejlede (HTTP {(int)tokResp.StatusCode}).");
        }

        string? oidcAccess;
        string? oidcId;
        string? oidcRefresh;
        using (var tokDoc = JsonDocument.Parse(tokRaw))
        {
            oidcAccess = GetString(tokDoc.RootElement, "access_token");
            oidcId = GetString(tokDoc.RootElement, "id_token");
            oidcRefresh = GetString(tokDoc.RootElement, "refresh_token");
        }

        if (string.IsNullOrWhiteSpace(oidcAccess) || string.IsNullOrWhiteSpace(oidcId))
        {
            return new DrtvLoginResult(false, "DR's OIDC token-svar manglede access_token eller id_token.");
        }

        var exchange = await ExchangeOidcForAccountTokenAsync(oidcAccess, oidcId, apiHttp, cancellationToken).ConfigureAwait(false);
        if (!exchange.Success || string.IsNullOrWhiteSpace(exchange.Token))
        {
            return new DrtvLoginResult(false, exchange.Error ?? "Kunne ikke udveksle OIDC-token på api.drtv-platform.dr.dk.");
        }

        var expiresUtc = ResolveTokenExpiryUtc(exchange.Token, string.Empty);
        var hasRefresh = !string.IsNullOrWhiteSpace(oidcRefresh);
        var statusMsg = hasRefresh
            ? "Logget ind på DR TV (med automatisk refresh_token-fornyelse)."
            : "Logget ind på DR TV (uden refresh_token; gen-logger automatisk med kodeord ved udløb).";

        PersistTokensLocked(
            config,
            exchange.Token,
            oidcAccess,
            oidcId,
            oidcRefresh ?? string.Empty,
            expiresUtc,
            statusMsg);

        _lastConfigEmail = email;
        _lastConfigPassword = password;

        return new DrtvLoginResult(true, statusMsg, hasRefresh, config.DrtvTokenExpiresUtc);
    }

    private async Task<TokenOutcome> ExchangeOidcForAccountTokenAsync(
        string oidcAccessToken,
        string oidcIdToken,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new
        {
            accessToken = oidcAccessToken,
            identityToken = oidcIdToken,
            scopes = new[] { "Catalog", "SettingsWrite" },
            device = "web_browser",
            optout = true,
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{PlatformApi}/authorization/exchange")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("Origin", "https://www.dr.dk");
        req.Headers.TryAddWithoutValidation("Referer", "https://www.dr.dk/");

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var raw = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var preview = raw.Length > 180 ? raw.Substring(0, 180) : raw;
            return TokenOutcome.Fail($"Token-exchange fejlede (HTTP {(int)resp.StatusCode}): {preview}");
        }

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        string? accountToken = null;
        string? fallbackToken = null;

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in root.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var tokenVal = GetStringIgnoreCase(entry, "Token")
                               ?? GetStringIgnoreCase(entry, "token")
                               ?? GetStringIgnoreCase(entry, "value");
                if (string.IsNullOrWhiteSpace(tokenVal))
                {
                    continue;
                }

                var tokenType = GetStringIgnoreCase(entry, "TokenType")
                                ?? GetStringIgnoreCase(entry, "tokenType")
                                ?? GetStringIgnoreCase(entry, "type")
                                ?? string.Empty;

                if (tokenType.Contains("UserAccount", StringComparison.OrdinalIgnoreCase))
                {
                    accountToken = tokenVal;
                    break;
                }

                fallbackToken ??= tokenVal;
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            accountToken = GetStringIgnoreCase(root, "Token")
                           ?? GetStringIgnoreCase(root, "token")
                           ?? GetStringIgnoreCase(root, "accessToken")
                           ?? GetStringIgnoreCase(root, "value");
        }

        var finalToken = CleanBearerToken(accountToken ?? fallbackToken);
        if (string.IsNullOrWhiteSpace(finalToken))
        {
            return TokenOutcome.Fail("Kunne ikke læse UserAccount-token fra exchange-svar.");
        }

        return TokenOutcome.Ok(finalToken);
    }

    private void PersistTokensLocked(
        PluginConfiguration config,
        string accountToken,
        string oidcAccessToken,
        string oidcIdToken,
        string refreshToken,
        DateTime expiresUtc,
        string statusMessage)
    {
        var cleanAccount = CleanBearerToken(accountToken);
        _runtimeAccountToken = cleanAccount;
        _lastConfigAccessToken = cleanAccount;
        _runtimeTokenExpiresUtc = expiresUtc;

        config.DrtvAccessToken = cleanAccount;
        config.DrtvOidcAccessToken = oidcAccessToken;
        config.DrtvOidcIdentityToken = oidcIdToken;
        config.DrtvRefreshToken = refreshToken;
        config.DrtvTokenExpiresUtc = expiresUtc == DateTime.MaxValue
            ? string.Empty
            : expiresUtc.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        config.DrtvLastLoginUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        config.DrtvLastLoginStatus = statusMessage;

        TrySaveConfig();
    }

    private static void TrySaveConfig()
    {
        try
        {
            Plugin.Instance?.SaveConfiguration();
        }
        catch
        {
            // Fortsæt i hukommelsen hvis konfigurationen ikke kan gemmes netop nu
        }
    }

    private static async Task<RedirectStepResult> FollowUntilTransactionOrCallbackAsync(
        HttpClient loginClient,
        string startUrl,
        CancellationToken cancellationToken)
    {
        var currentUrl = startUrl;

        for (var hop = 0; hop < 15; hop++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return new RedirectStepResult(null, null, "Ugyldigt redirect under DR-login.");
            }

            if (IsCallbackUri(uri))
            {
                return new RedirectStepResult(null, uri.ToString(), null);
            }

            var txMatch = TxIdRegex.Match(uri.AbsolutePath);
            if (uri.Host.Equals("login.dr.dk", StringComparison.OrdinalIgnoreCase) && txMatch.Success)
            {
                return new RedirectStepResult(Uri.UnescapeDataString(txMatch.Groups[1].Value), null, null);
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");

            using var resp = await loginClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (IsRedirectStatus(resp.StatusCode))
            {
                var location = resp.Headers.Location?.ToString();
                if (string.IsNullOrWhiteSpace(location) &&
                    resp.Headers.TryGetValues("Location", out var locVals))
                {
                    location = locVals.FirstOrDefault();
                }

                if (string.IsNullOrWhiteSpace(location))
                {
                    return new RedirectStepResult(null, null, $"DR returnerede redirect (HTTP {(int)resp.StatusCode}) uden Location.");
                }

                if (!Uri.TryCreate(uri, location, out var nextUri))
                {
                    return new RedirectStepResult(null, null, "Kunne ikke tolke redirect-URL fra DR.");
                }

                if (IsCallbackUri(nextUri))
                {
                    return new RedirectStepResult(null, nextUri.ToString(), null);
                }

                currentUrl = nextUri.ToString();
                continue;
            }

            if (resp.IsSuccessStatusCode)
            {
                var reqUri = resp.RequestMessage?.RequestUri ?? uri;
                var matchFinal = TxIdRegex.Match(reqUri.AbsolutePath);
                if (matchFinal.Success)
                {
                    return new RedirectStepResult(Uri.UnescapeDataString(matchFinal.Groups[1].Value), null, null);
                }

                return new RedirectStepResult(null, null, $"Uventet side under DR-login: {reqUri.Host}{reqUri.AbsolutePath}");
            }

            var errBody = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var errShort = errBody.Length > 180 ? errBody.Substring(0, 180) : errBody;
            return new RedirectStepResult(null, null, $"DR-login svarede HTTP {(int)resp.StatusCode}: {errShort}");
        }

        return new RedirectStepResult(null, null, "For mange redirects under DR-login.");
    }

    private static async Task<GraphQlResult> SendGraphQlAsync(
        HttpClient loginClient,
        string query,
        object variables,
        string referer,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new { query, variables });
        using var req = new HttpRequestMessage(HttpMethod.Post, LoginGraphQlEndpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("Origin", LoginBaseUrl);
        req.Headers.TryAddWithoutValidation("Referer", referer);

        using var resp = await loginClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var raw = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return new GraphQlResult(false, default, $"DR GraphQL svarede HTTP {(int)resp.StatusCode}");
        }

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (root.TryGetProperty("errors", out var errors) &&
            errors.ValueKind == JsonValueKind.Array &&
            errors.GetArrayLength() > 0)
        {
            var firstErr = errors[0];
            var msg = firstErr.ValueKind == JsonValueKind.Object ? GetString(firstErr, "message") : null;
            return new GraphQlResult(false, default, $"DR GraphQL-fejl: {msg ?? "ukendt fejl"}");
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return new GraphQlResult(false, default, "DR GraphQL manglede data-objekt i svaret.");
        }

        return new GraphQlResult(true, data.Clone(), null);
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsCallbackUri(Uri uri) =>
        (uri.Host.Equals("www.dr.dk", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("dr.dk", StringComparison.OrdinalIgnoreCase)) &&
        uri.AbsolutePath.StartsWith("/drtv/callback", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractCallbackError(string url)
    {
        var qs = ParseQueryFromUrl(url);
        if (!qs.TryGetValue("error", out var err) || string.IsNullOrWhiteSpace(err))
        {
            return null;
        }

        qs.TryGetValue("error_description", out var desc);
        return string.IsNullOrWhiteSpace(desc)
            ? $"DR OIDC-fejl: {err}"
            : $"DR OIDC-fejl ({err}): {desc}";
    }

    private static Dictionary<string, string> ParseQueryFromUrl(string url)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return dict;
        }

        var query = uri.Query;
        if (string.IsNullOrWhiteSpace(query))
        {
            return dict;
        }

        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=', StringComparison.Ordinal);
            if (idx <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(pair.Substring(0, idx).Replace('+', ' '));
            var val = Uri.UnescapeDataString(pair.Substring(idx + 1).Replace('+', ' '));
            dict[key] = val;
        }

        return dict;
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static DateTime ResolveTokenExpiryUtc(string jwtToken, string fallbackUtcText)
    {
        if (!string.IsNullOrWhiteSpace(jwtToken))
        {
            var parts = jwtToken.Split('.');
            if (parts.Length == 3)
            {
                try
                {
                    var payload = parts[1].Replace('-', '+').Replace('_', '/');
                    switch (payload.Length % 4)
                    {
                        case 2: payload += "=="; break;
                        case 3: payload += "="; break;
                    }

                    var jsonBytes = Convert.FromBase64String(payload);
                    using var doc = JsonDocument.Parse(jsonBytes);
                    if (doc.RootElement.TryGetProperty("exp", out var expProp) && expProp.TryGetInt64(out var expUnix))
                    {
                        return DateTimeOffset.FromUnixTimeSeconds(expUnix).UtcDateTime.AddSeconds(-60);
                    }
                }
                catch
                {
                    // Ignorér ugyldig JWT-payload og brug fallback
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackUtcText) &&
            DateTime.TryParseExact(
                fallbackUtcText.Replace(" UTC", string.Empty, StringComparison.OrdinalIgnoreCase).Trim(),
                "yyyy-MM-dd HH:mm",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return parsed;
        }

        return DateTime.UtcNow.AddMinutes(30);
    }

    private async Task<StreamResolution> FetchVideosEndpointAsync(
        string itemId,
        string? token,
        bool isAccountEndpoint,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        var routePrefix = isAccountEndpoint ? "account/items" : "items";
        var subSuffix = isAccountEndpoint ? "&sub=Registered" : string.Empty;

        var notFoundCount = 0;
        var protectedOnlyCount = 0;
        var hasDrm = false;
        var hasTechnicalIssue = false;
        var reasons = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resolution in VideoResolutions)
        {
            var url = $"{PlatformApi}/{routePrefix}/{Uri.EscapeDataString(itemId)}/videos?{VideoParams}&resolution={resolution}{subSuffix}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation("Origin", "https://www.dr.dk");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.dr.dk/");

            if (!string.IsNullOrWhiteSpace(token))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return StreamResolution.AuthFail(
                    $"DR TV afviste login-token (HTTP {(int)resp.StatusCode}).");
            }

            if (IsThrottledOrTransientStatus(resp.StatusCode))
            {
                throw new SourceRateLimitException(
                    $"DR TV video-API begrænsede adgang (HTTP {(int)resp.StatusCode})",
                    ParseRetryAfter(resp));
            }

            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                notFoundCount++;
                continue;
            }

            if (!resp.IsSuccessStatusCode)
            {
                return StreamResolution.Fail($"DR TV videosvar HTTP {(int)resp.StatusCode}");
            }

            var raw = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(raw)) { hasTechnicalIssue = true; reasons.Add("tomt svar"); continue; }
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                hasTechnicalIssue = true;
                reasons.Add("ukendt svarformat");
                continue;
            }

            var parsed = SelectBestHlsStream(doc.RootElement);
            if (parsed.Success) return parsed;
            if (parsed.IsConfirmedUnavailable) protectedOnlyCount++;
            hasDrm |= parsed.UnavailableKind == StreamUnavailableKind.Drm;
            hasTechnicalIssue |= parsed.UnavailableKind == StreamUnavailableKind.None;
            reasons.Add(parsed.Error);
        }

        if (notFoundCount == VideoResolutions.Length)
            return StreamResolution.Unavailable("Programmet er ikke tilgængeligt (HTTP 404/410 på alle kvaliteter)", StreamUnavailableKind.MissingLink, confirmed: true);
        if (notFoundCount > 0) reasons.Add("404/410 på nogle kvaliteter");
        var failure = "Ingen brugbar HLS · " + string.Join(" · ", reasons);
        // Every reported rendition was explicitly protected, or an endpoint
        // confirmed that resolution was unavailable. Never use protected media.
        return hasTechnicalIssue
            ? StreamResolution.Fail(failure)
            : StreamResolution.Unavailable(failure, hasDrm ? StreamUnavailableKind.Drm : StreamUnavailableKind.MissingLink,
                confirmed: protectedOnlyCount > 0 && protectedOnlyCount + notFoundCount == VideoResolutions.Length);
    }

    private StreamResolution SelectBestHlsStream(JsonElement array)
    {
        var candidates = new List<(int Priority, string Url, string Subtitle)>();
        var explicitlyProtectedCount = 0;
        var hasTechnicalIssue = false;
        var reasons = new HashSet<string>(StringComparer.Ordinal);
        if (array.GetArrayLength() == 0) reasons.Add("tom videoliste");

        foreach (var v in array.EnumerateArray())
        {
            if (v.ValueKind != JsonValueKind.Object)
            {
                hasTechnicalIssue = true;
                reasons.Add("ukendt videoformat");
                continue;
            }

            var streamUrl = GetString(v, "url")?.Trim();
            var fmt = GetString(v, "format") ?? string.Empty;
            var hls = fmt.Contains("hls", StringComparison.OrdinalIgnoreCase) ||
                streamUrl?.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) == true;
            if (v.TryGetProperty("drm", out var drm) && drm.ValueKind is not (JsonValueKind.Null or JsonValueKind.False))
            {
                var value = drm.ValueKind == JsonValueKind.String ? drm.GetString()?.Trim() : null;
                if (drm.ValueKind != JsonValueKind.String || (!string.IsNullOrWhiteSpace(value)
                    && !string.Equals(value,"None",StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(value,"false",StringComparison.OrdinalIgnoreCase)))
                {
                    var protectedVideo = drm.ValueKind == JsonValueKind.True ||
                        value?.ToLowerInvariant() is "true" or "widevine" or "fairplay" or "playready";
                    if (protectedVideo) explicitlyProtectedCount++;
                    else hasTechnicalIssue = true;
                    reasons.Add(protectedVideo ? (hls ? "DRM-beskyttet HLS" : "DRM-beskyttet video") : "ukendt DRM-markering");
                    continue;
                }
            }
            if (string.IsNullOrWhiteSpace(streamUrl)) { reasons.Add("manglende video-URL"); continue; }
            if (!hls)
            {
                reasons.Add(fmt.Contains("dash",StringComparison.OrdinalIgnoreCase) || streamUrl.Contains(".mpd",StringComparison.OrdinalIgnoreCase)
                    ? "DASH-format" : "andet format end HLS");
                continue;
            }

            var accessService = GetString(v, "accessService");
            var priority = string.Equals(accessService, "StandardVideo", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            var subtitleUrl = FindDanishSubtitleUrl(v);
            candidates.Add((priority, streamUrl, subtitleUrl));
        }

        if (candidates.Count == 0)
        {
            var failure = string.Join(" · ", reasons);
            return hasTechnicalIssue
                ? StreamResolution.Fail(failure)
                : StreamResolution.Unavailable(failure, explicitlyProtectedCount > 0 ? StreamUnavailableKind.Drm : StreamUnavailableKind.MissingLink,
                    confirmed: explicitlyProtectedCount > 0 && explicitlyProtectedCount == array.GetArrayLength());
        }

        var allowed = candidates.Where(c => IsAllowedStreamHost(c.Url)).OrderBy(c => c.Priority).ToList();
        if (allowed.Count == 0) return StreamResolution.Fail("HLS-adresse afvist af sikkerhedskontrollen");
        var best = allowed[0];
        if (!IsAllowedStreamHost(best.Url))
        {
            return StreamResolution.Fail("Stream-vært ikke på tilladt liste");
        }

        return StreamResolution.Ok(best.Url, best.Subtitle);
    }

    private async Task<DiscoveryOutcome> DiscoverItemsAsync(
        string input,
        int maxItems,
        string contentFilter,
        Dictionary<string, SeriesMeta?> seriesCache,
        HttpClient http,
        Action<string, int>? onDiscovery,
        CancellationToken cancellationToken,
        Action<DiscoveredItem>? onItem = null, HashSet<string>? categories = null, SyncRunControl? control = null)
    {
        async Task<string> ReadPageAsync(string url)
        {
            using var unit = await SyncRunControl.EnterAsync(control, cancellationToken).ConfigureAwait(false);
            return await SendGetStringAsync(url, http, cancellationToken).ConfigureAwait(false);
        }

        var items = new List<DiscoveredItem>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visitedContainers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var budget = new DiscoveryBudget();
        var rateLimited = false;
        TimeSpan? retryAfter = null;
        string? rateLimitError = null;
        var catalogIssues = new List<string>();
        var retiredLists = new List<string>();

        void RecordCatalogIssue(string issue)
        {
            if (!catalogIssues.Contains(issue, StringComparer.Ordinal))
                catalogIssues.Add(issue);
        }

        void RecordRateLimit(SourceRateLimitException ex)
        {
            rateLimited = true;
            rateLimitError = ex.Message;
            if (ex.RetryAfter.HasValue && (!retryAfter.HasValue || ex.RetryAfter.Value > retryAfter.Value))
            {
                retryAfter = ex.RetryAfter.Value;
            }
        }

        void AddPlayable(string? id, MediaItemKind kind, SeriesMeta? parentSeries, int? seasonNumber, int? episodeNumber, JsonElement card)
        {
            if (string.IsNullOrWhiteSpace(id) || !SafeItemIdRegex.IsMatch(id))
            {
                return;
            }

            if (!MatchesContentFilter(kind, contentFilter))
            {
                return;
            }

            if (items.Count < maxItems && seenIds.Add(id))
            {
                items.Add(new DiscoveredItem(id, kind, parentSeries, seasonNumber, episodeNumber)
                {
                    Card = onItem == null ? null : SourceMetadata.Read(card)
                });
                onItem?.Invoke(items[^1]);
                onDiscovery?.Invoke("Indekserer katalog...", items.Count);
            }
        }

        if (Guid.TryParse(input, out _))
        {
            if (seenIds.Add(input))
            {
                items.Add(new DiscoveredItem(input, MediaItemKind.Movie, null, null, null));
                onItem?.Invoke(items[^1]);
            }

            return new DiscoveryOutcome(items, false, null, null);
        }

        string? pagePath = null;
        if (DigitsOnlyRegex.IsMatch(input))
        {
            pagePath = $"/se/{input}";
        }
        else if (Uri.TryCreate(input, UriKind.Absolute, out var uri))
        {
            pagePath = NormalizeDrPagePath(uri);
        }

        if (string.IsNullOrWhiteSpace(pagePath))
        {
            return new DiscoveryOutcome(items, false, null, null);
        }

        var pageUrl = $"{PlatformApi}/page?{CatalogParams}&list_page_size=24&max_list_prefetch=10&path={Uri.EscapeDataString(pagePath)}&sub=Anonymous&text_entry_format=html";
        var pendingLists = new List<PendingList>();
        var containerQueue = new List<ContainerRef>();

        string pageJson;
        try
        {
            onDiscovery?.Invoke("Henter katalogside...", items.Count);
            pageJson = await ReadPageAsync(pageUrl).ConfigureAwait(false);
        }
        catch (SourceRateLimitException rlEx)
        {
            return new DiscoveryOutcome(items, true, rlEx.RetryAfter, rlEx.Message);
        }

        var listIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inlineListIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pagePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { pagePath };
        var links = new Queue<string>();
        var isCollection = pagePath.StartsWith("/kategorier/", StringComparison.OrdinalIgnoreCase)
            || pagePath.StartsWith("/liste/", StringComparison.OrdinalIgnoreCase);
        string shape = "";
        void Walk(JsonElement node, List<ContainerRef> containers, string slot, bool follow, bool preferInline = true)
        {
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in node.EnumerateArray()) Walk(child, containers, slot, follow, preferInline);
                return;
            }
            if (node.ValueKind != JsonValueKind.Object) return;
            var kind = (GetString(node, "type") ?? GetString(node, "itemType") ?? "").ToLowerInvariant();
            var id = GetString(node, "id") ?? GetString(node, "itemId");
            if (id != null && SafeItemIdRegex.IsMatch(id) &&
                kind is "movie" or "film" or "program" or "programme" or "episode" or "series" or "show" or "season")
            {
                ClassifyItem(node, contentFilter, null, null, AddPlayable, containers);
                return;
            }
            var listId = GetString(node, "listId") ?? ((slot is "list" or "lists" || kind == "list" || node.TryGetProperty("paging", out _)) ? id : null);
            // The public catalogue is explicitly requested with sub=Anonymous.
            // DR's bare Bookmarks widget is a personal-list placeholder, not a
            // public catalogue page (reported Unknown list, HTTP 404 in QA).
            // Exclude only the exact empty/reference-only widget, not similarly
            // named lists or a real inline list containing data/pagination.
            // Do not register an ignored ID: a later concrete inline list can
            // still be processed. Other fields/children are walked normally.
            if (!string.IsNullOrWhiteSpace(listId) && !IsAnonymousBookmarksPlaceholder(node, listId))
            {
                var newlySeen = listIds.Add(listId);
                var isInlineList = string.Equals(id, listId, StringComparison.OrdinalIgnoreCase) &&
                    (node.TryGetProperty("items", out _) || node.TryGetProperty("entries", out _));
                if (isInlineList && preferInline && inlineListIds.Add(listId))
                {
                    pendingLists.RemoveAll(p => p.ReferenceOnly && string.Equals(p.ListId, listId, StringComparison.OrdinalIgnoreCase));
                    CollectListItems(node, listId, contentFilter, AddPlayable, containers, pendingLists);
                }
                else if (newlySeen && !isInlineList)
                    pendingLists.Add(new PendingList(listId, 1, 1, ReferenceOnly: true));
            }
            if (follow && isCollection)
            {
                var path = GetString(node, "path") ?? GetString(node, "href") ?? GetString(node, "url") ?? GetString(node, "link");
                if (path != null && Uri.TryCreate(new Uri("https://www.dr.dk/"), path, out var u)
                    && u.Host is "www.dr.dk" or "dr.dk")
                {
                    var next = NormalizeDrPagePath(u);
                    if (Regex.IsMatch(next, @"^/(liste|serie|saeson|se|program)/", RegexOptions.IgnoreCase)
                        && pagePaths.Add(next)) links.Enqueue(next);
                }
            }
            foreach (var field in node.EnumerateObject())
            {
                if (field.Name is "navigation" or "menu" or "footer" or "recommendations" or "related" or "images" or "paging") continue;
                Walk(field.Value, containers, field.Name, follow, preferInline);
            }
        }

        categories?.UnionWith(Categories(pageJson));
        using (var doc = JsonDocument.Parse(pageJson))
        {
            var root = doc.RootElement;
            shape = root.ValueKind == JsonValueKind.Object
                ? string.Join(", ", root.EnumerateObject().Take(12).Select(f => f.Name)) : root.ValueKind.ToString();
            Walk(root, containerQueue, "root", true);
        }
        if (isCollection && items.Count == 0 && containerQueue.Count == 0 && pendingLists.Count == 0 && links.Count == 0)
        {
            // Public, server-rendered category links are useful when the page API omits rows.
            rateLimitError = "Kun offentlige sidelinks kunne læses. Oprydning er udsat.";
            try
            {
                var html = await ReadPageAsync("https://www.dr.dk/drtv" + pagePath).ConfigureAwait(false);
                categories?.UnionWith(Categories(html));
                foreach (Match match in Regex.Matches(html, """(?i)href\s*=\s*["'](?:https://www\.dr\.dk)?/drtv(/(?:liste|serie|saeson|se|program)/[^"'?#\s<>]+)""", RegexOptions.None, TimeSpan.FromSeconds(2)))
                {
                    var path = WebUtility.HtmlDecode(match.Groups[1].Value).TrimEnd('/');
                    if (pagePaths.Add(path)) links.Enqueue(path);
                }
                if (links.Count == 0) rateLimitError = $"Ingen genkendte titler på {pagePath}. API-felter: {shape}. Ingen programlinks i HTML.";
            }
            catch (SourceRateLimitException ex) { RecordRateLimit(ex); }
            catch (Exception ex) when (ex is not OperationCanceledException) { rateLimitError = $"API-felter: {shape}. Sidelinks: {ex.Message}"; }
        }
        while (links.Count > 0 && items.Count < maxItems && !rateLimited)
        {
            var next = links.Dequeue();
            onDiscovery?.Invoke($"Henter {next}", items.Count);
            try
            {
                var childUrl = pageUrl.Replace("path=" + Uri.EscapeDataString(pagePath) + "&", "path=" + Uri.EscapeDataString(next) + "&");
                using var child = JsonDocument.Parse(await ReadPageAsync(childUrl).ConfigureAwait(false));
                categories?.UnionWith(Categories(child.RootElement.GetRawText()));
                Walk(child.RootElement, containerQueue, "root", next.StartsWith("/liste/"));
            }
            catch (SourceRateLimitException ex) { RecordRateLimit(ex); }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                RecordCatalogIssue(ex is HttpRequestException request && request.StatusCode is { } status
                    ? $"Katalogunderside kunne ikke læses (HTTP {(int)status})."
                    : $"Katalogunderside kunne ikke læses ({ex.GetType().Name}).");
            }
        }

        foreach (var container in containerQueue)
        {
            if (items.Count >= maxItems || budget.ContainerCalls >= MaxContainerCallsPerRun || rateLimited)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            onDiscovery?.Invoke("Henter serier og sæsoner...", items.Count);
            await ExpandContainerAsync(
                container.Id,
                maxItems,
                contentFilter,
                container.ParentSeries,
                container.SeasonNumber,
                () => items.Count,
                AddPlayable,
                visitedContainers,
                seriesCache,
                budget,
                RecordRateLimit,
                http,
                cancellationToken, control).ConfigureAwait(false);
        }

        for (int listIndex = 0; listIndex < pendingLists.Count; listIndex++)
        {
            var pending = pendingLists[listIndex];
            if (items.Count >= maxItems || budget.ListCalls >= MaxListCallsPerRun || rateLimited)
            {
                break;
            }

            for (var page = pending.NextPage; page <= pending.TotalPages && items.Count < maxItems && budget.ListCalls < MaxListCallsPerRun && !rateLimited; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ListCalls++;
                onDiscovery?.Invoke($"Henter listeside {page}/{pending.TotalPages}...", items.Count);
                var listUrl = $"{PlatformApi}/lists/{Uri.EscapeDataString(pending.ListId)}?{CatalogParams}&page={page}&page_size=24&sub=Anonymous";
                try
                {
                    var extraContainers = new List<ContainerRef>();
                    using var doc = JsonDocument.Parse(await ReadPageAsync(listUrl).ConfigureAwait(false));
                    var before = items.Count + visitedContainers.Count;
                    categories?.UnionWith(Categories(doc.RootElement.GetRawText()));
                    Walk(doc.RootElement, extraContainers, "root", false, preferInline: false);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("paging", out var paging)
                        && paging.ValueKind == JsonValueKind.Object)
                    {
                        var last = ExtractPositiveInt(paging, "totalPages") ?? ExtractPositiveInt(paging, "total") ?? 1;
                        if (last > pending.TotalPages) pending = pending with { TotalPages = last };
                    }
                    if (before == items.Count + visitedContainers.Count && extraContainers.Count == 0 &&
                        doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("items", out var empty)
                        && empty.ValueKind == JsonValueKind.Array && empty.GetArrayLength() == 0) break;

                    foreach (var container in extraContainers)
                    {
                        if (items.Count >= maxItems || budget.ContainerCalls >= MaxContainerCallsPerRun || rateLimited)
                        {
                            break;
                        }

                        await ExpandContainerAsync(
                            container.Id,
                            maxItems,
                            contentFilter,
                            container.ParentSeries,
                            container.SeasonNumber,
                            () => items.Count,
                            AddPlayable,
                            visitedContainers,
                            seriesCache,
                            budget,
                            RecordRateLimit,
                            http,
                            cancellationToken, control).ConfigureAwait(false);
                    }
                }
                catch (SourceRateLimitException rlEx)
                {
                    RecordRateLimit(rlEx);
                    break;
                }
                catch (HttpRequestException ex) when (
                    ex.StatusCode == HttpStatusCode.NotFound &&
                    ex.Message.Contains("Unknown list", StringComparison.OrdinalIgnoreCase))
                {
                    // The page can contain references which DR has retired. Only skip
                    // this list; the remaining catalog can still supply valid titles.
                    // Keep the catalog incomplete so missing titles cannot be pruned.
                    var safeId = Regex.IsMatch(pending.ListId, @"^[A-Za-z0-9_-]{1,100}$")
                        ? $" [liste {pending.ListId}]"
                        : "";
                    var warning = $"Forældet DR-liste (HTTP 404: Unknown list){safeId}, side {page}. Automatisk fjernelse af ikke-genfundne titler er udsat.";
                    if (!retiredLists.Contains(warning, StringComparer.Ordinal)) retiredLists.Add(warning);
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    RecordCatalogIssue(ex is HttpRequestException request && request.StatusCode is { } status
                        ? $"Kataloglisteside {page} kunne ikke læses (HTTP {(int)status})."
                        : $"Kataloglisteside {page} kunne ikke læses ({ex.GetType().Name}).");
                    break;
                }
            }
        }

        // Preserve the first catalog warning when subsequent references also fail.
        var onlyRetired = !rateLimited && items.Count > 0 && rateLimitError == null && catalogIssues.Count == 0 && retiredLists.Count > 0;
        if (catalogIssues.Count > 0 || retiredLists.Count > 0)
            rateLimitError = string.Join(" ", new[] { rateLimitError ?? "" }.Concat(retiredLists).Concat(catalogIssues).Where(x => x.Length != 0));
        if (items.Count == 0 && !rateLimited && rateLimitError == null)
            rateLimitError = $"Ingen genkendte titler på {pagePath}. Felter: {shape}. Lister: {listIds.Count}, sider: {pagePaths.Count}, serieopslag: {visitedContainers.Count}.";
        return new DiscoveryOutcome(items, rateLimited, retryAfter, rateLimitError, onlyRetired);
    }

    private static bool IsAnonymousBookmarksPlaceholder(JsonElement node, string listId)
    {
        if (!string.Equals(listId, "Bookmarks", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var name in new[] { "items", "entries" })
        {
            if (node.TryGetProperty(name, out var entries) &&
                entries.ValueKind != JsonValueKind.Null &&
                (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > 0))
                return false;
        }
        // A concrete pagination claim is evidence of potential catalogue data.
        // Leave the normal fetch/completeness checks in place for such a list.
        if (node.TryGetProperty("paging", out var paging) && paging.ValueKind != JsonValueKind.Null)
        {
            if (paging.ValueKind != JsonValueKind.Object)
                return false;
            if ((ExtractPositiveInt(paging, "totalPages") ?? 0) > 1 ||
                (ExtractPositiveInt(paging, "total") ?? 0) > 1 ||
                (ExtractPositiveInt(paging, "page") ?? 0) > 1 ||
                (ExtractPositiveInt(paging, "totalItems") ?? 0) > 0)
                return false;
        }
        return true;
    }

    internal static bool ValidCategory(string slug) =>
        Regex.IsMatch(slug, @"^[\p{L}\p{N}_-]{1,100}$");

    internal static IEnumerable<string> Categories(string body) =>
        Regex.Matches(WebUtility.HtmlDecode(body).Replace("\\/", "/"), @"/kategorier/([\p{L}\p{N}_-]+)", RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value.ToLowerInvariant()).Where(ValidCategory).Distinct();

    internal static async Task<string[]> GetCategoriesAsync(HttpClient http, CancellationToken token)
    {
        var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in new[] { $"{PlatformApi}/page?{CatalogParams}&path=%2Fkategorier&sub=Anonymous", "https://www.dr.dk/drtv/kategorier/" })
        {
            try { list.UnionWith(Categories(await SendGetStringAsync(url, http, token).ConfigureAwait(false))); }
            catch (HttpRequestException) { }
        }
        return list.OrderBy(x => x).ToArray();
    }

    private static string NormalizeDrPagePath(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (string.IsNullOrWhiteSpace(path) ||
            path.Equals("/drtv", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/drtv/", StringComparison.OrdinalIgnoreCase))
        {
            return "/";
        }

        if (path.StartsWith("/drtv/", StringComparison.OrdinalIgnoreCase))
        {
            path = path.Substring("/drtv".Length);
        }

        return path.Length > 1 ? path.TrimEnd('/') : path;
    }

    private static void ClassifyItem(
        JsonElement item,
        string contentFilter,
        SeriesMeta? parentSeries,
        int? parentSeasonNumber,
        Action<string?, MediaItemKind, SeriesMeta?, int?, int?, JsonElement> addPlayable,
        List<ContainerRef> containerQueue)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var id = GetString(item, "id") ?? GetString(item, "itemId");
        var type = (GetString(item, "type") ?? GetString(item, "itemType") ?? string.Empty).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(id) || !SafeItemIdRegex.IsMatch(id))
        {
            return;
        }

        if (type is "program" or "movie" or "film" or "programme")
        {
            addPlayable(id, MediaItemKind.Movie, null, null, null, item);
        }
        else if (type == "episode")
        {
            var sNum = ExtractSeasonNumber(item, parentSeasonNumber);
            var eNum = ExtractPositiveInt(item, "episodeNumber");
            addPlayable(id, MediaItemKind.Episode, parentSeries, sNum, eNum, item);
        }
        else if (type is "show" or "series" or "season")
        {
            if (string.Equals(contentFilter, "movies", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var sNum = type == "season" ? ExtractSeasonNumber(item, parentSeasonNumber) : parentSeasonNumber;
            if (!containerQueue.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)))
            {
                containerQueue.Add(new ContainerRef(id, parentSeries, sNum));
            }
        }
    }

    private static void CollectListItems(
        JsonElement listObj,
        string listId,
        string contentFilter,
        Action<string?, MediaItemKind, SeriesMeta?, int?, int?, JsonElement> addPlayable,
        List<ContainerRef> containerQueue,
        List<PendingList> pendingLists)
    {
        var hadItems = false;

        if ((listObj.TryGetProperty("items", out var itemsProp) || listObj.TryGetProperty("entries", out itemsProp)) && itemsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsProp.EnumerateArray())
            {
                hadItems = true;
                ClassifyItem(item, contentFilter, null, null, addPlayable, containerQueue);
            }
        }

        if (string.IsNullOrWhiteSpace(listId))
        {
            return;
        }

        var page = 1;
        var totalPages = 1;
        if (listObj.TryGetProperty("paging", out var pagingProp) && pagingProp.ValueKind == JsonValueKind.Object)
        {
            if (pagingProp.TryGetProperty("page", out var pVal) && pVal.ValueKind == JsonValueKind.Number && pVal.TryGetInt32(out var pNum) && pNum >= 1)
            {
                page = pNum;
            }

            if (pagingProp.TryGetProperty("total", out var tVal) && tVal.ValueKind == JsonValueKind.Number && tVal.TryGetInt32(out var tNum) && tNum >= 1)
            {
                totalPages = tNum;
            }
        }

        if (pagingProp.ValueKind == JsonValueKind.Object)
                totalPages = ExtractPositiveInt(pagingProp, "totalPages") ?? ExtractPositiveInt(pagingProp, "total") ?? totalPages;
        var maxTargetPage = totalPages;
        if (!hadItems)
        {
            pendingLists.Add(new PendingList(listId, 1, totalPages));
        }
        else if (page < totalPages)
        {
            pendingLists.Add(new PendingList(listId, page + 1, maxTargetPage));
        }
    }

    private async Task ExpandContainerAsync(
        string containerId,
        int maxItems,
        string contentFilter,
        SeriesMeta? parentSeries,
        int? parentSeasonNumber,
        Func<int> currentCount,
        Action<string?, MediaItemKind, SeriesMeta?, int?, int?, JsonElement> addPlayable,
        HashSet<string> visitedContainers,
        Dictionary<string, SeriesMeta?> seriesCache,
        DiscoveryBudget budget,
        Action<SourceRateLimitException> onRateLimit,
        HttpClient http,
        CancellationToken cancellationToken, SyncRunControl? control)
    {
        if (currentCount() >= maxItems || !visitedContainers.Add(containerId) || budget.ContainerCalls >= MaxContainerCallsPerRun)
        {
            return;
        }

        budget.ContainerCalls++;
        var url = $"{PlatformApi}/items/{Uri.EscapeDataString(containerId)}?{CatalogParams}&expand=all&sub=Anonymous";

        try
        {
            List<ContainerRef> nestedContainers = new();
            using (await SyncRunControl.EnterAsync(control, cancellationToken).ConfigureAwait(false))
            {
                using var doc = JsonDocument.Parse(await SendGetStringAsync(url, http, cancellationToken).ConfigureAwait(false));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return;
                }

                var type = (GetString(root, "type") ?? string.Empty).ToLowerInvariant();
                if (type is "program" or "movie" or "film" or "programme")
                {
                    addPlayable(GetString(root, "id"), MediaItemKind.Movie, null, null, null, root);
                    return;
                }

                if (type == "episode")
                {
                    var sNum = ExtractSeasonNumber(root, parentSeasonNumber);
                    var eNum = ExtractPositiveInt(root, "episodeNumber");
                    addPlayable(GetString(root, "id"), MediaItemKind.Episode, parentSeries, sNum, eNum, root);
                    return;
                }

                var currentSeries = parentSeries;
                var currentSeasonNumber = parentSeasonNumber;

                if (type is "show" or "series")
                {
                    currentSeries = BuildSeriesMeta(root, containerId);
                    if (Plugin.Instance?.Configuration.ExtendedMetadata != false)
                    {
                        await SupplementPageAsync(root,containerId,currentSeries.Metadata,http,cancellationToken).ConfigureAwait(false);
                        currentSeries = currentSeries with { Description = currentSeries.Metadata.Plot };
                    }
                    seriesCache[currentSeries.Id] = currentSeries;
                }
                else if (type == "season")
                {
                    currentSeasonNumber = ExtractSeasonNumber(root, parentSeasonNumber);
                    if (currentSeries == null)
                    {
                        var showId = GetString(root, "showId");
                        if (!string.IsNullOrWhiteSpace(showId))
                        {
                            currentSeries = await FetchSeriesMetaAsync(showId, seriesCache, http, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }

                CollectChildArray(root, "episodes", contentFilter, currentSeries, currentSeasonNumber, addPlayable, nestedContainers);
                CollectChildArray(root, "seasons", contentFilter, currentSeries, currentSeasonNumber, addPlayable, nestedContainers);

            }
            foreach (var childContainer in nestedContainers)
            {
                if (currentCount() >= maxItems || budget.ContainerCalls >= MaxContainerCallsPerRun)
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                await ExpandContainerAsync(
                    childContainer.Id,
                    maxItems,
                    contentFilter,
                    childContainer.ParentSeries,
                    childContainer.SeasonNumber,
                    currentCount,
                    addPlayable,
                    visitedContainers,
                    seriesCache,
                    budget,
                    onRateLimit,
                    http,
                    cancellationToken, control).ConfigureAwait(false);
            }
        }
        catch (SourceRateLimitException rlEx)
        {
            onRateLimit(rlEx);
        }
        catch
        {
            throw; // Incomplete discovery must not be used for deletion.
        }
    }

    private static void CollectChildArray(
        JsonElement parent,
        string propName,
        string contentFilter,
        SeriesMeta? parentSeries,
        int? parentSeasonNumber,
        Action<string?, MediaItemKind, SeriesMeta?, int?, int?, JsonElement> addPlayable,
        List<ContainerRef> nestedContainers)
    {
        if (!parent.TryGetProperty(propName, out var container))
        {
            return;
        }

        JsonElement array;
        if (container.ValueKind == JsonValueKind.Array)
        {
            array = container;
        }
        else if (container.ValueKind == JsonValueKind.Object &&
                 container.TryGetProperty("items", out var itemsProp) &&
                 itemsProp.ValueKind == JsonValueKind.Array)
        {
            array = itemsProp;
        }
        else
        {
            return;
        }

        foreach (var child in array.EnumerateArray())
        {
            ClassifyItem(child, contentFilter, parentSeries, parentSeasonNumber, addPlayable, nestedContainers);
        }
    }

    internal Task<MediaItemInfo?> ReadRegisteredAsync(string id, bool episode, HttpClient http, CancellationToken token) =>
        FetchItemMetadataAsync(new DiscoveredItem(id, episode ? MediaItemKind.Episode : MediaItemKind.Movie, null, null, null),
            new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), http, token);

    private static async Task SupplementPageAsync(JsonElement item, string id, SourceMetadata metadata, HttpClient http, CancellationToken token)
    {
        if (metadata.Plot.Length > 0 && metadata.Fields.ContainsKey("genre") && metadata.Fields.ContainsKey("mpaa")) return;
        var path = GetString(item,"path") ?? GetString(item,"url");
        if (string.IsNullOrWhiteSpace(path) || !Uri.TryCreate(new Uri("https://www.dr.dk/"),path,out var uri)
            || uri.Host is not ("www.dr.dk" or "dr.dk")) return;
        var page = NormalizeDrPagePath(uri);
        if (!Regex.IsMatch(page,@"^/(se|program|serie|episode|film)/",RegexOptions.IgnoreCase)) return;
        try
        {
            var json = await SendGetStringAsync($"{PlatformApi}/page?{CatalogParams}&path={Uri.EscapeDataString(page)}&sub=Anonymous&text_entry_format=html",
                http,token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            void Visit(JsonElement node)
            {
                if (node.ValueKind == JsonValueKind.Array)
                {
                    foreach (var child in node.EnumerateArray()) Visit(child);
                    return;
                }
                if (node.ValueKind != JsonValueKind.Object) return;
                if (string.Equals(GetString(node,"id") ?? GetString(node,"itemId"),id,StringComparison.OrdinalIgnoreCase))
                    metadata.FillFrom(SourceMetadata.Read(node));
                foreach (var field in node.EnumerateObject())
                    if (field.Name is "item" or "entries" or "content" or "sections" or "data" or "items" or "program" or "page")
                        Visit(field.Value);
            }
            Visit(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !token.IsCancellationRequested))
        {
            // An optional detail page returning 404 must never mark the video as expired.
        }
    }

    private static async Task<string> ItemJsonAsync(string id, HttpClient http, CancellationToken token)
    {
        var url = $"{PlatformApi}/items/{Uri.EscapeDataString(id)}?{CatalogParams}&sub=Anonymous";
        try { return await SendGetStringAsync(url + "&expand=all",http,token).ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return await SendGetStringAsync(url,http,token).ConfigureAwait(false);
        }
    }

    private async Task<MediaItemInfo?> FetchItemMetadataAsync(
        DiscoveredItem discovered,
        Dictionary<string, SeriesMeta?> seriesCache,
        Dictionary<string, int?> seasonCache,
        HttpClient http,
        CancellationToken cancellationToken,
        Action<string>? onPhase = null)
    {
        var raw = await ItemJsonAsync(discovered.Id, http, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var type = (GetString(root, "type") ?? string.Empty).ToLowerInvariant();
        var showId = GetString(root, "showId") ?? discovered.ParentSeries?.Id ?? string.Empty;
        var isEpisode = type == "episode" || discovered.Kind == MediaItemKind.Episode || !string.IsNullOrWhiteSpace(showId);

        var fullTitle = GetString(root, "title") ?? GetString(root, "contextualTitle") ?? $"DR TV {discovered.Id}";
        onPhase?.Invoke("Metadata · læser beskrivelse, år og genrer · " + fullTitle);
        var details = SourceMetadata.Read(root);
        details.FillFrom(discovered.Card);
        if (Plugin.Instance?.Configuration.ExtendedMetadata != false)
        {
            if (details.Plot.Length == 0 || !details.Fields.ContainsKey("genre") || !details.Fields.ContainsKey("mpaa"))
                onPhase?.Invoke("Metadata · kontrollerer supplerende beskrivelse/genre · " + fullTitle);
            await SupplementPageAsync(root,discovered.Id,details,http,cancellationToken).ConfigureAwait(false);
        }
        onPhase?.Invoke("Metadata · finder billedreferencer · " + fullTitle);
        var desc = details.Plot;
        var year = details.Year;
        var cover = ResolveCoverUrl(root);
        var backdrop = ResolveBackdropUrl(root);

        if (isEpisode && !string.IsNullOrWhiteSpace(showId))
        {
            var series = discovered.ParentSeries;
            if (series == null || !string.Equals(series.Id, showId, StringComparison.OrdinalIgnoreCase))
            {
                onPhase?.Invoke("Metadata · henter serieoplysninger · " + fullTitle);
                series = await FetchSeriesMetaAsync(showId, seriesCache, http, cancellationToken).ConfigureAwait(false);
            }

            if (series != null)
            {
                var seasonNumber = ExtractSeasonNumber(root, discovered.SeasonNumber);
                if (!seasonNumber.HasValue)
                {
                    var seasonId = GetString(root, "seasonId");
                    if (!string.IsNullOrWhiteSpace(seasonId))
                    {
                        onPhase?.Invoke("Metadata · henter sæsonoplysninger · " + fullTitle);
                        seasonNumber = await FetchSeasonNumberAsync(seasonId, seasonCache, http, cancellationToken).ConfigureAwait(false);
                    }
                }

                var episodeNumber = ExtractPositiveInt(root, "episodeNumber") ?? discovered.EpisodeNumber;
                if (episodeNumber is <= 0)
                {
                    episodeNumber = null;
                }

                var episodeTitle = ResolveEpisodeTitle(root, fullTitle, series.Title);
                // Only inherit show-level classifications, never its cast, date or external IDs.
                foreach (var tag in new[] { "genre", "country", "studio" })
                    if (!details.Fields.ContainsKey(tag) && series.Metadata.Fields.TryGetValue(tag, out var field))
                        details.Fields[tag] = new List<string>(field);

                return new MediaItemInfo
                {
                    Kind = MediaItemKind.Episode,
                    Provider = ProviderKey,
                    ItemId = discovered.Id,
                    Title = fullTitle,
                    EpisodeTitle = episodeTitle,
                    Description = desc,
                    Year = year,
                    Metadata = details,
                    ShowMetadata = series.Metadata,
                    CoverUrl = cover,
                    BackdropUrl = backdrop,
                    SeriesId = series.Id,
                    SeriesTitle = series.Title,
                    SeriesDescription = series.Description,
                    SeriesYear = series.Year,
                    SeriesCoverUrl = series.CoverUrl,
                    SeriesBackdropUrl = series.BackdropUrl,
                    SeasonNumber = seasonNumber ?? 1,
                    EpisodeNumber = episodeNumber,
                };
            }
        }

        if (isEpisode) return null; // Do not export incomplete episodes as movies.

        return new MediaItemInfo
        {
            Kind = MediaItemKind.Movie,
            Provider = ProviderKey,
            ItemId = discovered.Id,
            Title = fullTitle,
            Description = desc,
            Year = year,
            Metadata = details,
            CoverUrl = cover,
            BackdropUrl = backdrop,
        };
    }

    private async Task<SeriesMeta?> FetchSeriesMetaAsync(
        string showId,
        Dictionary<string, SeriesMeta?> seriesCache,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        if (seriesCache.TryGetValue(showId, out var cached))
        {
            return cached;
        }

        try
        {
            var raw = await ItemJsonAsync(showId, http, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                seriesCache[showId] = null;
                return null;
            }

            var meta = BuildSeriesMeta(doc.RootElement, showId);
            if (Plugin.Instance?.Configuration.ExtendedMetadata != false)
            {
                await SupplementPageAsync(doc.RootElement,showId,meta.Metadata,http,cancellationToken).ConfigureAwait(false);
                meta = meta with { Description = meta.Metadata.Plot };
            }
            seriesCache[showId] = meta;
            return meta;
        }
        catch (SourceRateLimitException)
        {
            throw;
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            seriesCache[showId] = null;
            return null;
        }
    }

    private async Task<int?> FetchSeasonNumberAsync(
        string seasonId,
        Dictionary<string, int?> seasonCache,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        if (seasonCache.TryGetValue(seasonId, out var cached))
        {
            return cached;
        }

        try
        {
            var raw = await SendGetStringAsync($"{PlatformApi}/items/{Uri.EscapeDataString(seasonId)}?{CatalogParams}&sub=Anonymous", http, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            var num = doc.RootElement.ValueKind == JsonValueKind.Object
                ? ExtractPositiveInt(doc.RootElement, "seasonNumber")
                : null;
            seasonCache[seasonId] = num;
            return num;
        }
        catch (SourceRateLimitException)
        {
            throw;
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            seasonCache[seasonId] = null;
            return null;
        }
    }

    private static SeriesMeta BuildSeriesMeta(JsonElement root, string fallbackId)
    {
        var id = GetString(root, "id") ?? fallbackId;
        var title = GetString(root, "title") ?? GetString(root, "contextualTitle") ?? $"DR TV Serie {id}";
        var details = SourceMetadata.Read(root);
        var desc = details.Plot;
        var year = details.Year;
        var cover = ResolveCoverUrl(root);
        var backdrop = ResolveBackdropUrl(root);
        return new SeriesMeta(id, title, desc, year, cover, backdrop) { Metadata = details };
    }

    private static string ResolveEpisodeTitle(JsonElement root, string fullTitle, string seriesTitle)
    {
        var epName = GetString(root, "episodeName");
        if (!string.IsNullOrWhiteSpace(epName))
        {
            return epName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(seriesTitle) &&
            fullTitle.StartsWith(seriesTitle, StringComparison.OrdinalIgnoreCase))
        {
            var remainder = fullTitle.Substring(seriesTitle.Length).TrimStart(' ', ':', '-', '–', '|');
            if (!string.IsNullOrWhiteSpace(remainder))
            {
                return remainder;
            }
        }

        return fullTitle;
    }

    private static string NormalizeContentFilter(string? raw)
    {
        var val = (raw ?? "auto").Trim().ToLowerInvariant();
        return val is "movies" or "series" ? val : "auto";
    }

    private static bool MatchesContentFilter(MediaItemKind kind, string filter) =>
        filter switch
        {
            "movies" => kind == MediaItemKind.Movie,
            "series" => kind == MediaItemKind.Episode,
            _ => true,
        };

    private static string FormatDisplayTitle(MediaItemInfo item) =>
        item.Kind == MediaItemKind.Episode && !string.IsNullOrWhiteSpace(item.SeriesTitle)
            ? (item.EpisodeTitle.StartsWith(item.SeriesTitle + ":", StringComparison.OrdinalIgnoreCase) ? item.EpisodeTitle : $"{item.SeriesTitle} - {item.EpisodeTitle}")
            : item.Title;

    private static string CleanBearerToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring("Bearer ".Length).Trim();
        }

        return trimmed;
    }

    private static bool IsThrottledOrTransientStatus(HttpStatusCode code) =>
        (int)code == 429 ||
        code is HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.BadGateway
            or HttpStatusCode.GatewayTimeout
            or HttpStatusCode.RequestTimeout;

    private static TimeSpan? ParseRetryAfter(HttpResponseMessage resp)
    {
        var ra = resp.Headers.RetryAfter;
        if (ra == null)
        {
            return null;
        }

        if (ra.Delta.HasValue && ra.Delta.Value > TimeSpan.Zero)
        {
            return ra.Delta.Value;
        }

        if (ra.Date.HasValue)
        {
            var diff = ra.Date.Value.UtcDateTime - DateTime.UtcNow;
            if (diff > TimeSpan.Zero)
            {
                return diff;
            }
        }

        return null;
    }

    private static async Task<string> SendGetStringAsync(string url, HttpClient http, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("Origin", "https://www.dr.dk");
        req.Headers.TryAddWithoutValidation("Referer", "https://www.dr.dk/");

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (IsThrottledOrTransientStatus(resp.StatusCode))
        {
            throw new SourceRateLimitException(
                $"DR API midlertidigt begrænset (HTTP {(int)resp.StatusCode})",
                ParseRetryAfter(resp));
        }

        if (!resp.IsSuccessStatusCode)
        {
            var shortBody = body.Length > 220 ? body.Substring(0, 220) : body;
            throw new HttpRequestException($"DR API HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}): {shortBody}", null, resp.StatusCode);
        }

        return body;
    }

    private static string? GetString(JsonElement obj, string propName)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.Number && propName.EndsWith("id", StringComparison.OrdinalIgnoreCase)) return prop.GetRawText();
        if (prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static string? GetStringIgnoreCase(JsonElement obj, string propName)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }

        return null;
    }

    private static int? ExtractPositiveInt(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num) && num >= 0)
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
            parsed >= 0)
        {
            return parsed;
        }

        return null;
    }

    private static int? ExtractSeasonNumber(JsonElement root, int? fallback)
    {
        var direct = ExtractPositiveInt(root, "seasonNumber");
        if (direct.HasValue)
        {
            return direct;
        }

        if (root.TryGetProperty("season", out var seasonObj) && seasonObj.ValueKind == JsonValueKind.Object)
        {
            var nested = ExtractPositiveInt(seasonObj, "seasonNumber");
            if (nested.HasValue)
            {
                return nested;
            }
        }

        return fallback;
    }

    private static int? ExtractYear(JsonElement root)
    {
        var year = ExtractPositiveInt(root, "releaseYear");
        return year is > 1900 and < 2100 ? year : null;
    }

    private static string ResolveCoverUrl(JsonElement root) =>
        ResolveImageByOrder(root, new[] { "poster", "tile", "wallpaper", "square" });

    private static string ResolveBackdropUrl(JsonElement root) =>
        ResolveImageByOrder(root, new[] { "wallpaper", "tile" });

    private static string ResolveImageByOrder(JsonElement root, string[] preferredKeys)
    {
        if (!root.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        foreach (var key in preferredKeys)
        {
            var url = TryExtractHttpsUrl(images, key);
            if (!string.IsNullOrWhiteSpace(url))
            {
                return url;
            }
        }

        foreach (var prop in images.EnumerateObject())
        {
            var url = TryExtractHttpsUrl(images, prop.Name);
            if (!string.IsNullOrWhiteSpace(url))
            {
                return url;
            }
        }

        return string.Empty;
    }

    private static string TryExtractHttpsUrl(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var prop))
        {
            return string.Empty;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            var val = prop.GetString();
            return (!string.IsNullOrWhiteSpace(val) && val.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ? val : string.Empty;
        }

        if (prop.ValueKind == JsonValueKind.Object)
        {
            var val = GetString(prop, "link") ?? GetString(prop, "url");
            return (!string.IsNullOrWhiteSpace(val) && val.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ? val : string.Empty;
        }

        return string.Empty;
    }

    private static string FindDanishSubtitleUrl(JsonElement videoObj)
    {
        if (!videoObj.TryGetProperty("subtitles", out var subs) || subs.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var bestScore = int.MaxValue;
        var bestUrl = string.Empty;

        foreach (var sub in subs.EnumerateArray())
        {
            if (sub.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (sub.TryGetProperty("isHardSubs", out var hardProp) && hardProp.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            var subUrl = GetString(sub, "link") ?? GetString(sub, "url");
            if (string.IsNullOrWhiteSpace(subUrl) ||
                !subUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                !subUrl.Contains(".vtt", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var lang = (GetString(sub, "language") ?? string.Empty).ToLowerInvariant();
            var isHoH = lang.Contains("hardofhearing", StringComparison.Ordinal) ||
                        lang.Contains("combined", StringComparison.Ordinal) ||
                        subUrl.Contains("hardofhearing", StringComparison.OrdinalIgnoreCase);

            int score;
            if ((lang == "danishlanguagesubtitles" || lang.StartsWith("da", StringComparison.Ordinal)) && !isHoH)
            {
                score = 0;
            }
            else if (lang.Contains("foreign", StringComparison.Ordinal) && !isHoH)
            {
                score = 1;
            }
            else if (lang.Contains("combined", StringComparison.Ordinal) || lang.StartsWith("da", StringComparison.Ordinal))
            {
                score = 2;
            }
            else
            {
                score = 3;
            }

            if (score < bestScore)
            {
                bestScore = score;
                bestUrl = subUrl;
            }
        }

        return bestUrl;
    }

    public sealed record SeriesMeta(string Id, string Title, string Description, int? Year, string CoverUrl, string BackdropUrl)
    {
        public SourceMetadata Metadata { get; set; } = new();
    }

    private sealed record ContainerRef(string Id, SeriesMeta? ParentSeries, int? SeasonNumber);

    public sealed record DiscoveredItem(string Id, MediaItemKind Kind, SeriesMeta? ParentSeries, int? SeasonNumber, int? EpisodeNumber)
    {
        public bool? IsNews { get; set; }
        public SourceMetadata? Card { get; set; }
    }

    private sealed record PendingList(string ListId, int NextPage, int TotalPages, bool ReferenceOnly = false);

    private sealed record DiscoveryOutcome(List<DiscoveredItem> Items, bool RateLimited, TimeSpan? RetryAfter, string? Error, bool HasOnlyRetiredLists = false);

    private sealed record TokenOutcome(bool Success, string? Token, string? Error)
    {
        public static TokenOutcome Ok(string token) => new TokenOutcome(true, token, null);

        public static TokenOutcome Fail(string error) => new TokenOutcome(false, null, error);
    }

    private sealed record RedirectStepResult(string? TransactionId, string? CallbackUrl, string? Error);

    private sealed record GraphQlResult(bool Success, JsonElement DataObject, string? Error);

    private sealed class DiscoveryBudget
    {
        public int ContainerCalls { get; set; }

        public int ListCalls { get; set; }
    }
}
