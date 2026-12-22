using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    public string ServerBaseUrl { get; set; } = string.Empty;

    public string OutputDirectory { get; set; } = string.Empty;

    public bool SeparateMoviesAndSeriesFolders { get; set; } = true;

    public bool RemoveInvalidItems { get; set; } = true;

    public bool TriggerLibraryScan { get; set; } = true;

    public bool UseDirectStreamUrls { get; set; } = true;

    public bool AutoResumePartialSync { get; set; } = true;

    public int WorkerCount { get; set; } = 2;

    // Manual is the backwards-compatible default. Automatic is deliberately
    // conservative about the remote source, with at most eight concurrent titles.
    public string WorkerMode { get; set; } = "manual";

    public int EffectiveWorkerCount(int? logicalCpus = null)
    {
        if (string.Equals(WorkerMode, "auto", StringComparison.OrdinalIgnoreCase))
            return Math.Clamp((logicalCpus ?? Environment.ProcessorCount) / 2, 1, 8);
        return Math.Clamp(WorkerCount, 1, 16);
    }

    // Disk work is independently configurable. Auto is a conservative
    // starting point, not a network or storage benchmark.
    public int ExportWorkerCount { get; set; } = 2;
    public string ExportWorkerMode { get; set; } = "manual";

    public int EffectiveExportWorkerCount(int? logicalCpus = null)
    {
        if (string.Equals(ExportWorkerMode, "auto", StringComparison.OrdinalIgnoreCase))
            return Math.Clamp((logicalCpus ?? Environment.ProcessorCount) / 4, 1, 4);
        return Math.Clamp(ExportWorkerCount, 1, 8);
    }

    public string LastCatalogAttemptUtc { get; set; } = "";

    public int PartialSyncDelayMinutes { get; set; } = 5;

    public bool ExtendedMetadata { get; set; } = true;
    public bool IncludePeople { get; set; } = true;
    public bool DownloadCovers { get; set; } = true;
    public bool DownloadBackgrounds { get; set; } = true;
    public bool DownloadExtras { get; set; } = true;
    public bool UpdateNfo { get; set; } = true;
    public bool PreserveFields { get; set; } = true;
    public bool PreferBestHls { get; set; } = true;
    public int CatalogIntervalHours { get; set; }
    public string LastFullUtc { get; set; } = "";
    public List<string> KnownCategories { get; set; } = new();
    public List<string> ExcludedCategories { get; set; } = new();

    public int PartialSyncBatchSize { get; set; } = 120;

    public string DrtvEmail { get; set; } = string.Empty;

    public string DrtvPassword { get; set; } = string.Empty;

    public string DrtvAccessToken { get; set; } = string.Empty;

    public string DrtvOidcAccessToken { get; set; } = string.Empty;

    public string DrtvOidcIdentityToken { get; set; } = string.Empty;

    public string DrtvRefreshToken { get; set; } = string.Empty;

    public string DrtvTokenExpiresUtc { get; set; } = string.Empty;

    public string DrtvLastLoginUtc { get; set; } = string.Empty;

    public string DrtvLastLoginStatus { get; set; } = string.Empty;

    public List<SourceEntry> Sources { get; set; } = new List<SourceEntry>();
}

public class SourceEntry
{
    // Strict allowlist: retained legacy configuration is inert, including explicit provider overrides.
    public bool IsSupported()
    {
        if (!string.IsNullOrWhiteSpace(Provider) &&
            !string.Equals(Provider, "auto", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Provider, "drtv", StringComparison.OrdinalIgnoreCase)) return false;
        var value = (Url ?? "").Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(value, @"^(?:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|\d+)$")) return true;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443 && string.IsNullOrEmpty(uri.UserInfo)
            && (uri.Host == "dr.dk" || uri.Host.EndsWith(".dr.dk", StringComparison.OrdinalIgnoreCase));
    }

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public string Provider { get; set; } = "auto";

    public string ContentFilter { get; set; } = "auto";

    public bool Enabled { get; set; } = true;

    public int MaxItems { get; set; } = 0;

    // Checkpoint committed only after successful export of the batch.
    public string SyncCycleKey { get; set; } = string.Empty;

    public string SyncCatalogJson { get; set; } = string.Empty;

    public List<string> SyncProcessedIds { get; set; } = new List<string>();

    public List<string> SyncValidKeys { get; set; } = new List<string>();

    public List<string> SyncProtectedKeys { get; set; } = new List<string>();
    public List<string> SyncConfirmedUnavailableKeys { get; set; } = new();

    public List<string> SyncFilteredIds { get; set; } = new();
    public List<string> SyncFailedIds { get; set; } = new();
    public List<string> SyncDrmIds { get; set; } = new();
    public List<string> SyncUnavailableIds { get; set; } = new();
    public int UnavailableCount { get; set; }
    public int DrmCount { get; set; }
    public int MissingLinkCount { get; set; }
    public List<string> SkipDetails { get; set; } = new();
    public string CatalogWarning { get; set; } = "";
    public string SyncCatalogWarning { get; set; } = "";
    public bool SyncHasOnlyRetiredListWarnings { get; set; }
    public int FilteredCount { get; set; }
    public int UnclassifiedCount { get; set; }
    public bool SyncHadUncertainErrors { get; set; }

    public List<string> FoundCategories { get; set; } = new();
    public List<string> RecentQuality { get; set; } = new();
    public string MetadataStatus { get; set; } = "";
    public int HdCount { get; set; }
    public int FullHdCount { get; set; }
    public int QualityCount { get; set; }
    public string LastQuality { get; set; } = "";
    public int ValidCount { get; set; }

    public int AddedCount { get; set; }

    public int RemovedCount { get; set; }

    public int InvalidCount { get; set; }

    public string LastSyncUtc { get; set; } = string.Empty;

    public string NextPartialSyncUtc { get; set; } = string.Empty;

    public string LastError { get; set; } = string.Empty;

    public List<string> InvalidDetails { get; set; } = new List<string>();

    // v35 reported explicit all-quality DRM/missing-response combinations as
    // errors. Only migrate a complete report whose count and every reason match.
    // Unknown, mixed, partial or truncated reports still require a rescan.
    public bool ReclassifyLegacyDrmReport()
    {
        const string suffix = "): Ingen brugbar HLS · DRM-beskyttet HLS · 404/410 på nogle kvaliteter";
        if (!IsSupported() || !string.IsNullOrEmpty(SyncCycleKey) || InvalidCount <= 0 ||
            InvalidDetails.Count != InvalidCount || SkipDetails.Count != 0 ||
            DrmCount != 0 || MissingLinkCount != 0 || UnavailableCount != 0 ||
            !System.Linq.Enumerable.All(InvalidDetails, x => x.EndsWith(suffix, StringComparison.Ordinal)))
            return false;
        DrmCount = UnavailableCount = InvalidCount;
        SkipDetails = new List<string>(InvalidDetails);
        InvalidCount = 0;
        InvalidDetails.Clear();
        const string retired = "Kataloget kunne ikke verificeres fuldstændigt. Eksisterende titler bevaret. Forældet DR-liste (HTTP 404: Unknown list), side ";
        if (LastError.StartsWith(retired, StringComparison.Ordinal) &&
            System.Text.RegularExpressions.Regex.IsMatch(LastError[retired.Length..], @"^\d+\. Oprydning er udsat\.$"))
        {
            CatalogWarning = LastError;
            LastError = "";
        }
        return true;
    }

    public void AddFailureDetails(IEnumerable<string> details)
    {
        InvalidDetails = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Distinct(
            System.Linq.Enumerable.Concat(InvalidDetails, details), StringComparer.Ordinal));
    }
}
