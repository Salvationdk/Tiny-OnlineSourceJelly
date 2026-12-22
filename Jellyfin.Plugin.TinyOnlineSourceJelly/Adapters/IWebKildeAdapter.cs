using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;

public enum MediaItemKind
{
    Movie,
    Episode,
}

public interface IWebKildeAdapter
{
    string ProviderKey { get; }

    bool CanHandle(string url);

    bool IsAllowedStreamHost(string url);

    Task<ScrapeResult> ScrapeItemsAsync(SourceEntry source, HttpClient http, CancellationToken cancellationToken);

    Task<StreamResolution> ResolveStreamAsync(string itemId, HttpClient http, CancellationToken cancellationToken);
}

public interface IProgressAwareWebKildeAdapter : IWebKildeAdapter
{
    Task<ScrapeResult> ScrapeItemsAsync(
        SourceEntry source,
        HttpClient http,
        Action<ScrapeProgressUpdate>? onProgress,
        CancellationToken cancellationToken,
        Action<MediaItemInfo>? onReady = null, IEnumerable<string>? knownIds = null,
        Action<int, string>? onWorker = null, SyncRunControl? control = null);
}

public sealed record ScrapeProgressUpdate(
    string Phase,
    int CurrentIndex,
    int TotalItems,
    string CurrentTitle,
    int ValidCount,
    int InvalidCount,
    string? LatestError = null,
    int CatalogFound = 0,
    int CatalogProcessed = 0,
    int CatalogValid = 0,
    bool CatalogTotalKnown = false,
    int CatalogFiltered = 0, int CatalogFailed = 0, int CatalogUnclassified = 0,
    int CatalogUnavailable = 0, int CatalogDrm = 0, int CatalogMissingLink = 0,
    string? LatestSkipped = null, string? CatalogWarning = null);

public class MediaItemInfo
{
    public SourceMetadata Metadata { get; set; } = new();
    public SourceMetadata ShowMetadata { get; set; } = new();
    public int Height { get; set; }
    public long Kbps { get; set; }
    public bool? IsNews { get; set; }

    public MediaItemKind Kind { get; set; } = MediaItemKind.Movie;

    public string Provider { get; set; } = string.Empty;

    public string ItemId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string EpisodeTitle { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public int? Year { get; set; }

    public string CoverUrl { get; set; } = string.Empty;

    public string BackdropUrl { get; set; } = string.Empty;

    public string SeriesId { get; set; } = string.Empty;

    public string SeriesTitle { get; set; } = string.Empty;

    public string SeriesDescription { get; set; } = string.Empty;

    public int? SeriesYear { get; set; }

    public string SeriesCoverUrl { get; set; } = string.Empty;

    public string SeriesBackdropUrl { get; set; } = string.Empty;

    public int? SeasonNumber { get; set; }

    public int? EpisodeNumber { get; set; }

    public string SubtitleUrl { get; set; } = string.Empty;

    public string SubtitleLanguage { get; set; } = "da";

    public string DirectStreamUrl { get; set; } = string.Empty;

    public bool UseRedirectEndpoint { get; set; } = true;
}

public sealed class SourceRateLimitException : Exception
{
    public TimeSpan? RetryAfter { get; }

    public SourceRateLimitException(string message, TimeSpan? retryAfter = null, Exception? inner = null)
        : base(message, inner)
    {
        RetryAfter = retryAfter;
    }
}

public sealed record UnavailableItemDetail(string ItemId, string Title, string Classification, string Reason);

public enum StreamUnavailableKind { None, Drm, MissingLink }

public class ScrapeResult
{
    public bool AbortExport { get; set; }

    public bool IsPartial { get; set; }

    public TimeSpan? RecommendedRetryDelay { get; set; }

    public List<string> FilteredIds { get; set; } = new();
    public List<string> FailedIds { get; set; } = new();
    public List<string> DrmIds { get; set; } = new();
    public List<string> UnavailableIds { get; set; } = new();
    public List<UnavailableItemDetail> UnavailableDetails { get; set; } = new();
    public string CatalogWarning { get; set; } = "";
    public bool HasOnlyRetiredListWarnings { get; set; }
    public int CatalogValid { get; set; }
    public int CatalogFiltered { get; set; }
    public int CatalogFailed { get; set; }
    public int CatalogUnclassified { get; set; }
    public int CatalogDrm { get; set; }
    public int CatalogMissingLink { get; set; }
    public int CatalogUnavailable => CatalogDrm + CatalogMissingLink;
    public int CatalogProcessed => CatalogValid + CatalogFiltered + CatalogFailed + CatalogUnclassified + CatalogUnavailable;
    public int DiscoveredTotal { get; set; }

    public string CycleKey { get; set; } = string.Empty;

    public string CatalogJson { get; set; } = string.Empty;

    public List<string> ProcessedIds { get; set; } = new List<string>();

    public List<string> ValidKeys { get; set; } = new List<string>();

    public List<string> ProtectedKeys { get; set; } = new List<string>();
    public List<string> ConfirmedUnavailableKeys { get; set; } = new();

    public bool HasUncertainErrors { get; set; }

    public string ErrorMessage { get; set; } = string.Empty;

    public List<MediaItemInfo> ValidItems { get; set; } = new List<MediaItemInfo>();

    public List<string> InvalidDetails { get; set; } = new List<string>();
}

public class StreamResolution
{
    public bool Success { get; set; }

    public bool IsAuthError { get; set; }

    public bool IsConfirmedUnavailable { get; set; }

    public StreamUnavailableKind UnavailableKind { get; set; }

    public string StreamUrl { get; set; } = string.Empty;

    public string SubtitleUrl { get; set; } = string.Empty;

    public string Error { get; set; } = string.Empty;

    public static StreamResolution Ok(string streamUrl, string subtitleUrl = "") =>
        new StreamResolution { Success = true, StreamUrl = streamUrl, SubtitleUrl = subtitleUrl };

    public static StreamResolution Fail(string error) =>
        new StreamResolution { Success = false, Error = error };

    public static StreamResolution Unavailable(string error, StreamUnavailableKind kind, bool confirmed) =>
        new StreamResolution { Success = false, IsConfirmedUnavailable = confirmed, UnavailableKind = kind, Error = error };

    public static StreamResolution AuthFail(string error) =>
        new StreamResolution { Success = false, IsAuthError = true, Error = error };
}
