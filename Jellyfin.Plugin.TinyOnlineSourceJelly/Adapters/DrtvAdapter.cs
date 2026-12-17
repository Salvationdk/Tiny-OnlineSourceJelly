using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;

public class DrtvAdapter : IWebKildeAdapter
{
    private const string CdnApi = "https://production-cdn.dr-massive.com/api";
    private const string IslApi = "https://isl.dr-massive.com/api";
    private const string DefaultParams = "device=web_browser&ff=idp%2Cldp%2Crpt&lang=da";
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly string[] AllowedHosts = new[]
    {
        "dr.dk",
        ".dr.dk",
        ".akamaized.net",
        ".dr-massive.com",
        ".cloudfront.net",
    };

    private static readonly Regex ItemIdRegex = new Regex(@"_(\d+)(?:[/?#]|$)", RegexOptions.Compiled);
    private static readonly Regex HtmlSeItemRegex = new Regex(@"/drtv/se/[^""'\s<>\\]*?_(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DigitsOnlyRegex = new Regex(@"^\d+$", RegexOptions.Compiled);

    private readonly SemaphoreSlim _tokenLock = new SemaphoreSlim(1, 1);
    private string? _cachedToken;
    private DateTime _tokenExpiresUtc = DateTime.MinValue;

    public string ProviderKey => "drtv";

    public bool CanHandle(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        if (DigitsOnlyRegex.IsMatch(trimmed))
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

    public async Task<ScrapeResult> ScrapeItemsAsync(SourceEntry source, HttpClient http, CancellationToken cancellationToken)
    {
        var result = new ScrapeResult();
        var maxItems = Math.Clamp(source.MaxItems <= 0 ? 30 : source.MaxItems, 1, 200);
        var itemIds = await DiscoverItemIdsAsync(source.Url.Trim(), maxItems, http, cancellationToken).ConfigureAwait(false);

        if (itemIds.Count == 0)
        {
            result.InvalidDetails.Add($"Fandt ingen DR TV program-ID'er ud fra: {source.Url}");
            return result;
        }

        foreach (var itemId in itemIds.Take(maxItems))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var item = await FetchItemMetadataAsync(itemId, http, cancellationToken).ConfigureAwait(false);
                if (item == null)
                {
                    result.InvalidDetails.Add($"{itemId}: mangler metadata eller offers");
                    continue;
                }

                var stream = await ResolveStreamInternalAsync(itemId, item.ResolutionId, http, cancellationToken).ConfigureAwait(false);
                if (!stream.Success || !IsAllowedStreamHost(stream.StreamUrl))
                {
                    result.InvalidDetails.Add($"{item.Title} ({itemId}): {stream.Error}");
                    continue;
                }

                result.ValidItems.Add(new MediaItemInfo
                {
                    Provider = ProviderKey,
                    ItemId = itemId,
                    Title = item.Title,
                    Description = item.Description,
                    Year = item.Year,
                    CoverUrl = item.CoverUrl,
                    SubtitleUrl = stream.SubtitleUrl,
                    SubtitleLanguage = "da",
                    UseRedirectEndpoint = true,
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.InvalidDetails.Add($"{itemId}: {ex.Message}");
            }
        }

        return result;
    }

    public async Task<StreamResolution> ResolveStreamAsync(string itemId, HttpClient http, CancellationToken cancellationToken)
    {
        if (!DigitsOnlyRegex.IsMatch(itemId))
        {
            return StreamResolution.Fail("Ugyldigt DR TV itemId");
        }

        var item = await FetchItemMetadataAsync(itemId, http, cancellationToken).ConfigureAwait(false);
        if (item == null)
        {
            return StreamResolution.Fail("Programmet har ingen tilgængelige streams lige nu");
        }

        return await ResolveStreamInternalAsync(itemId, item.ResolutionId, http, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<string>> DiscoverItemIdsAsync(string input, int maxItems, HttpClient http, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddId(string id)
        {
            if (DigitsOnlyRegex.IsMatch(id) && seen.Add(id))
            {
                ids.Add(id);
            }
        }

        if (DigitsOnlyRegex.IsMatch(input))
        {
            AddId(input);
            return ids;
        }

        // Direkte programside (/drtv/se/..._123456)
        if (input.Contains("/drtv/se/", StringComparison.OrdinalIgnoreCase))
        {
            var m = ItemIdRegex.Match(input);
            if (m.Success)
            {
                AddId(m.Groups[1].Value);
                return ids;
            }
        }

        // Hvis URL indeholder serie/sæson-ID, prøv DR's item-endpoint med expand=all
        var urlIdMatch = ItemIdRegex.Match(input);
        if (urlIdMatch.Success)
        {
            var containerId = urlIdMatch.Groups[1].Value;
            try
            {
                var rawJson = await SendGetStringAsync($"{CdnApi}/items/{containerId}?{DefaultParams}&expand=all", http, null, cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(rawJson);
                CollectChildItemIds(doc.RootElement, AddId);
            }
            catch
            {
                // Fortsæt til HTML-fallback
            }
        }

        // HTML-fallback: find alle /drtv/se/..._ID links på siden
        if (ids.Count < maxItems && Uri.TryCreate(input, UriKind.Absolute, out var uri) &&
            (uri.Host.Equals("dr.dk", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".dr.dk", StringComparison.OrdinalIgnoreCase)))
        {
            var html = await SendGetStringAsync(input, http, null, cancellationToken).ConfigureAwait(false);
            foreach (Match m in HtmlSeItemRegex.Matches(html))
            {
                AddId(m.Groups[1].Value);
                if (ids.Count >= maxItems)
                {
                    break;
                }
            }
        }

        return ids;
    }

    private static void CollectChildItemIds(JsonElement element, Action<string> addId)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("type", out var typeProp) &&
                typeProp.ValueKind == JsonValueKind.String &&
                (string.Equals(typeProp.GetString(), "episode", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(typeProp.GetString(), "program", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(typeProp.GetString(), "movie", StringComparison.OrdinalIgnoreCase)))
            {
                if (element.TryGetProperty("id", out var idProp))
                {
                    var idStr = idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : idProp.ToString();
                    if (!string.IsNullOrWhiteSpace(idStr))
                    {
                        addId(idStr);
                    }
                }
            }

            foreach (var prop in element.EnumerateObject())
            {
                if (prop.NameEquals("episodes") || prop.NameEquals("items") || prop.NameEquals("seasons"))
                {
                    CollectChildItemIds(prop.Value, addId);
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                CollectChildItemIds(child, addId);
            }
        }
    }

    private async Task<DrtvMeta?> FetchItemMetadataAsync(string itemId, HttpClient http, CancellationToken cancellationToken)
    {
        var raw = await SendGetStringAsync($"{CdnApi}/items/{itemId}?{DefaultParams}", http, null, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        string? resolutionId = null;
        if (root.TryGetProperty("offers", out var offers) && offers.ValueKind == JsonValueKind.Array)
        {
            foreach (var offer in offers.EnumerateArray())
            {
                if (offer.TryGetProperty("resolutionId", out var resProp) && resProp.ValueKind == JsonValueKind.String)
                {
                    var candidate = resProp.GetString();
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        resolutionId = candidate;
                        break;
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(resolutionId))
        {
            return null;
        }

        var title = GetString(root, "title") ?? $"DR TV {itemId}";
        var desc = GetString(root, "description") ?? GetString(root, "shortDescription") ?? string.Empty;
        int? year = null;
        if (root.TryGetProperty("releaseYear", out var yearProp) && yearProp.TryGetInt32(out var y) && y > 1900 && y < 2100)
        {
            year = y;
        }

        var cover = ResolveImageUrl(root);
        return new DrtvMeta(title, desc, year, cover, resolutionId);
    }

    private async Task<StreamResolution> ResolveStreamInternalAsync(string itemId, string resolutionId, HttpClient http, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAnonymousTokenAsync(http, forceRefresh: attempt == 1, cancellationToken).ConfigureAwait(false);
            var url = $"{IslApi}/account/items/{itemId}/videos?{DefaultParams}&delivery=stream&resolution={Uri.EscapeDataString(resolutionId)}&sub=Anonymous";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("X-Authorization", $"Bearer {token}");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.dr.dk/");

            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if ((int)resp.StatusCode is 401 or 403 && attempt == 0)
            {
                continue;
            }

            if (!resp.IsSuccessStatusCode)
            {
                return StreamResolution.Fail($"HTTP {(int)resp.StatusCode}");
            }

            var raw = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return StreamResolution.Fail("Uventet videosvar fra DR API");
            }

            var candidates = new List<(int Priority, string Url, string Subtitle)>();
            foreach (var v in doc.RootElement.EnumerateArray())
            {
                if (v.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var streamUrl = GetString(v, "url");
                if (string.IsNullOrWhiteSpace(streamUrl))
                {
                    continue;
                }

                var fmt = (GetString(v, "format") ?? string.Empty).ToLowerInvariant();
                if (!fmt.Contains("hls", StringComparison.Ordinal) && !streamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var accessService = GetString(v, "accessService");
                var priority = string.Equals(accessService, "StandardVideo", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                var subtitleUrl = FindDanishSubtitleUrl(v);
                candidates.Add((priority, streamUrl, subtitleUrl));
            }

            var best = candidates.OrderBy(c => c.Priority).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(best.Url))
            {
                return StreamResolution.Fail("Ingen HLS-stream fundet");
            }

            if (!IsAllowedStreamHost(best.Url))
            {
                return StreamResolution.Fail("Stream-vært ikke på tilladt liste");
            }

            return StreamResolution.Ok(best.Url, best.Subtitle);
        }

        return StreamResolution.Fail("Token blev afvist");
    }

    private async Task<string> GetAnonymousTokenAsync(HttpClient http, bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && !string.IsNullOrWhiteSpace(_cachedToken) && DateTime.UtcNow < _tokenExpiresUtc)
        {
            return _cachedToken;
        }

        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && !string.IsNullOrWhiteSpace(_cachedToken) && DateTime.UtcNow < _tokenExpiresUtc)
            {
                return _cachedToken;
            }

            var url = $"{IslApi}/authorization/anonymous-sso?{DefaultParams}";
            var payload = JsonSerializer.Serialize(new
            {
                deviceId = Guid.NewGuid().ToString(),
                scopes = new[] { "Catalog" },
                optout = true,
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Origin", "https://www.dr.dk");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.dr.dk/");

            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var raw = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(raw);
            string? token = null;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in doc.RootElement.EnumerateArray())
                {
                    var val = GetString(entry, "value");
                    if (string.IsNullOrWhiteSpace(val))
                    {
                        continue;
                    }

                    if (string.Equals(GetString(entry, "type"), "UserAccount", StringComparison.OrdinalIgnoreCase))
                    {
                        token = val;
                        break;
                    }

                    token ??= val;
                }
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException("Kunne ikke hente anonymt DR TV token");
            }

            _cachedToken = token;
            _tokenExpiresUtc = DateTime.UtcNow.AddMinutes(30);
            return token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static async Task<string> SendGetStringAsync(string url, HttpClient http, Dictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://www.dr.dk/");
        if (headers != null)
        {
            foreach (var kv in headers)
            {
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }

        using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string? GetString(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static string ResolveImageUrl(JsonElement root)
    {
        if (!root.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        foreach (var key in new[] { "poster", "tile", "wallpaper", "square" })
        {
            var url = GetString(images, key);
            if (!string.IsNullOrWhiteSpace(url) && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return url;
            }
        }

        foreach (var prop in images.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var url = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(url) && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    return url;
                }
            }
        }

        return string.Empty;
    }

    private static string FindDanishSubtitleUrl(JsonElement videoObj)
    {
        if (!videoObj.TryGetProperty("subtitles", out var subs) || subs.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        string fallback = string.Empty;
        foreach (var sub in subs.EnumerateArray())
        {
            if (sub.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var subUrl = GetString(sub, "link") ?? GetString(sub, "url");
            if (string.IsNullOrWhiteSpace(subUrl) || !subUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var lang = (GetString(sub, "language") ?? string.Empty).ToLowerInvariant();
            if (lang.StartsWith("da", StringComparison.Ordinal))
            {
                return subUrl;
            }

            if (string.IsNullOrEmpty(fallback) && subUrl.Contains(".vtt", StringComparison.OrdinalIgnoreCase))
            {
                fallback = subUrl;
            }
        }

        return fallback;
    }

    private sealed record DrtvMeta(string Title, string Description, int? Year, string CoverUrl, string ResolutionId);
}