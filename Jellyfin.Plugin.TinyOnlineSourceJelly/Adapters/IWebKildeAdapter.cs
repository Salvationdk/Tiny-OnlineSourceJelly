using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;

public interface IWebKildeAdapter
{
    string ProviderKey { get; }

    bool CanHandle(string url);

    bool IsAllowedStreamHost(string url);

    Task<ScrapeResult> ScrapeItemsAsync(SourceEntry source, HttpClient http, CancellationToken cancellationToken);

    Task<StreamResolution> ResolveStreamAsync(string itemId, HttpClient http, CancellationToken cancellationToken);
}

public class MediaItemInfo
{
    public string Provider { get; set; } = string.Empty;

    public string ItemId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public int? Year { get; set; }

    public string CoverUrl { get; set; } = string.Empty;

    public string SubtitleUrl { get; set; } = string.Empty;

    public string SubtitleLanguage { get; set; } = "da";

    public string DirectStreamUrl { get; set; } = string.Empty;

    public bool UseRedirectEndpoint { get; set; } = true;
}

public class ScrapeResult
{
    public List<MediaItemInfo> ValidItems { get; set; } = new List<MediaItemInfo>();

    public List<string> InvalidDetails { get; set; } = new List<string>();
}

public class StreamResolution
{
    public bool Success { get; set; }

    public string StreamUrl { get; set; } = string.Empty;

    public string SubtitleUrl { get; set; } = string.Empty;

    public string Error { get; set; } = string.Empty;

    public static StreamResolution Ok(string streamUrl, string subtitleUrl = "") =>
        new StreamResolution { Success = true, StreamUrl = streamUrl, SubtitleUrl = subtitleUrl };

    public static StreamResolution Fail(string error) =>
        new StreamResolution { Success = false, Error = error };
}