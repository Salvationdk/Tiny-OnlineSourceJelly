using System.Net;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;

// Only explicit HTML media sources. Never run scripts or forward DR credentials.
public sealed class StreamImdbAdapter : IWebKildeAdapter
{
    private const string Root = "https://streamimdb.ru/";
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 3_000_000 };
    private readonly HttpClient client;
    public StreamImdbAdapter() : this(Client) { }
    internal StreamImdbAdapter(HttpClient http) => client = http;
    public string ProviderKey => "streamimdb";
    public bool IsAllowedStreamHost(string url) =>
        Uri.TryCreate(url,UriKind.Absolute,out var u) && u.Scheme == "https" && u.IsDefaultPort &&
        u.UserInfo == "" && u.Host == "streamimdb.ru" && u.Fragment == "";
    private static bool Valid(string id) => Regex.IsMatch(id,@"\A[a-z0-9][a-z0-9-]{0,63}\z");
    private static string Id(Uri page) => page.AbsolutePath.StartsWith("/movie/",StringComparison.Ordinal)
        ? page.AbsolutePath[7..].TrimEnd('/') : "";
    public bool CanHandle(string url) => IsAllowedStreamHost(url) &&
        (new Uri(url).AbsolutePath == "/" || Valid(Id(new Uri(url))));

    private static string Clean(string html) => Regex.Replace(html,@"(?is)<(script|style|template)\b[^>]*>.*?</\1\s*>|<!--.*?-->"," ",RegexOptions.None,TimeSpan.FromSeconds(1));
    private static IEnumerable<string> Links(string html,string pattern) =>
        Regex.Matches(html,pattern,RegexOptions.IgnoreCase|RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1))
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value));
    private async Task<string> Read(string url,CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,url);
        request.Headers.UserAgent.ParseAdd("TinyOnlineSourceJelly/1.0");
        using var response = await client.SendAsync(request,token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
    }

    private async Task<(StreamResolution Result,MediaItemInfo? Item,BestHls? Best)> Find(string id,CancellationToken token)
    {
        if (!Valid(id)) return (StreamResolution.Fail("Ugyldigt film-id."),null,null);
        var page = new Uri(Root+"movie/"+id);
        var html = Clean(await Read(page.AbsoluteUri,token).ConfigureAwait(false));
        var title = Regex.Match(html,@"(?is)<title\b[^>]*>(.*?)</title>",RegexOptions.None,TimeSpan.FromSeconds(1)).Groups[1].Value;
        title = WebUtility.HtmlDecode(title).Trim();
        var year = Regex.Match(title,@"\((\d{4})\)");
        title = Regex.Replace(title,@"(?i)^Watch\s+|\s+\(\d{4}\).*|\s+\|.*","").Trim();
        if (title.Length is 0 or > 200) title = id.Replace('-',' ');
        foreach (var src in Links(html,"""<(?:video|source)\s[^>]{0,2048}?(?<![\w-])src\s*=\s*["']([^"']+)["']""").Distinct().Take(8))
        {
            if (!Uri.TryCreate(page,src,out var u) || !IsAllowedStreamHost(u.AbsoluteUri) ||
                !u.AbsolutePath.EndsWith(".m3u8",StringComparison.OrdinalIgnoreCase)) continue;
            var master = await Read(u.AbsoluteUri,token).ConfigureAwait(false);
            if (master.Contains("#EXT-X-SESSION-KEY")) continue;
            var best = BestHls.Parse(u,master,IsAllowedStreamHost);
            if (best == null) continue;
            var variant = best.Playlist.TrimEnd().Split('\n').Last().Trim();
            var media = await Read(variant,token).ConfigureAwait(false);
            if (!media.TrimStart('\uFEFF').StartsWith("#EXTM3U") || media.Contains("#EXT-X-KEY") ||
                !media.Contains("#EXTINF:") || !media.Contains("#EXT-X-ENDLIST")) continue;
            var segments = media.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
                .Where(x => !x.StartsWith('#')).Concat(Links(media,@"\bURI=""([^""]+)""")).ToArray();
            if (segments.Length == 0 || !segments.All(x => Uri.TryCreate(new Uri(variant),x,out var segment) &&
                IsAllowedStreamHost(segment.AbsoluteUri))) continue;
            return (StreamResolution.Ok(u.AbsoluteUri),new MediaItemInfo {
                Provider = ProviderKey, ItemId = id, Title = title, Height = best.Height, Kbps = best.Kbps,
                Year = year.Success ? int.Parse(year.Groups[1].Value) : null,
                DirectStreamUrl = u.AbsoluteUri, UseRedirectEndpoint = false
            },best);
        }
        return (StreamResolution.Fail("Ingen direkte HLS-master med læsbar videovariant på StreamIMDB."),null,null);
    }

    private static bool Recoverable(Exception e,CancellationToken token) =>
        e is HttpRequestException or FormatException or RegexMatchTimeoutException ||
        (e is OperationCanceledException && !token.IsCancellationRequested);
    private static string Reason(Exception e) => e is HttpRequestException { StatusCode: {} code }
        ? "StreamIMDB HTTP " + (int)code : "Kunne ikke læse StreamIMDB eller HLS.";

    internal async Task<(StreamResolution Result,BestHls? Best)> Playback(string id,CancellationToken token)
    {
        try
        {
            var found = await Find(id,token).ConfigureAwait(false);
            return (found.Result,found.Best);
        }
        catch (Exception e) when (Recoverable(e,token)) { return (StreamResolution.Fail(Reason(e)),null); }
    }

    public async Task<StreamResolution> ResolveStreamAsync(string itemId,HttpClient http,CancellationToken cancellationToken) =>
        (await Playback(itemId,cancellationToken).ConfigureAwait(false)).Result;

    public async Task<ScrapeResult> ScrapeItemsAsync(SourceEntry source,HttpClient http,CancellationToken cancellationToken)
    {
        // The front page is a rotating selection. Missing links never prove expiry.
        var result = new ScrapeResult();
        if (!CanHandle(source.Url) || source.ContentFilter == "series")
            return new ScrapeResult { AbortExport = true, ErrorMessage = "Vælg StreamIMDBs forside eller en filmside og tillad film." };
        var id = Id(new Uri(source.Url));
        try
        {
            var ids = new HashSet<string>();
            if (id.Length > 0) ids.Add(id);
            else
            {
                var html = Clean(await Read(Root,cancellationToken).ConfigureAwait(false));
                foreach (var link in Links(html,"""<a\s[^>]{0,2048}?(?<![\w-])href\s*=\s*["']([^"']+)["']"""))
                    if (Uri.TryCreate(new Uri(Root),link,out var page) && IsAllowedStreamHost(page.AbsoluteUri) &&
                        Valid(Id(page))) ids.Add(Id(page));
            }
            result.DiscoveredTotal = ids.Count;
            foreach (var key in ids)
            {
                if (source.MaxItems > 0 && result.ValidItems.Count >= source.MaxItems) break;
                try
                {
                    var found = await Find(key,cancellationToken).ConfigureAwait(false);
                    if (found.Item != null)
                    {
                        result.ValidItems.Add(found.Item);
                        result.ValidKeys.Add(ProviderKey+":"+key);
                        result.CatalogValid++;
                        continue;
                    }
                    result.InvalidDetails.Add(key+" · "+found.Result.Error);
                }
                catch (Exception e) when (Recoverable(e,cancellationToken))
                {
                    result.InvalidDetails.Add(key+" · "+Reason(e));
                    if (e is HttpRequestException { StatusCode: HttpStatusCode.UnavailableForLegalReasons or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized })
                    { result.CatalogFailed++; break; }
                }
                result.CatalogFailed++;
            }
        }
        catch (Exception e) when (Recoverable(e,cancellationToken)) { result.InvalidDetails.Add(Reason(e)); }
        result.AbortExport = result.ValidItems.Count == 0;
        result.ErrorMessage = result.InvalidDetails.FirstOrDefault() ?? (result.AbortExport ? "Ingen genkendelige filmsider fundet." : "");
        result.HasUncertainErrors = result.InvalidDetails.Count > 0;
        result.CatalogWarning = result.ErrorMessage;
        return result;
    }
}
