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

    private static IEnumerable<string> MediaSources(string html,string raw)
    {
        foreach (var src in Links(html,"""<(?:video|source)\s[^>]{0,2048}?\s?(?<![\w-])(?:data-)?src\s*=\s*["']([^"']+)["']"""))
            yield return src;
        foreach (var src in Links(html,"""\sdata-(?:hls|stream|playlist|video-url|file)\s*=\s*["']([^"']+)["']"""))
            yield return src;
        // Read literal player configuration values only. Never evaluate script code.
        foreach (var script in Links(raw,@"(?s)<script\b[^>]*>(.*?)</script\s*>"))
        {
            var json = Regex.Replace(script,@"<[^>]*>"," ",RegexOptions.None,TimeSpan.FromSeconds(1)).Replace(@"\/","/").Replace(@"\u002F","/",StringComparison.OrdinalIgnoreCase)
                .Replace(@"\u0026","&");
            foreach (var src in Links(json,"""(?:^|[,{;\s])["']?(?:contentUrl|file|hls|hlsUrl|playlistUrl|streamUrl|src)["']?\s*[:=]\s*["']([^"'<>\s]{1,2048}\.m3u8(?:\?[^"'<>\s]*)?)["']"""))
                yield return src;
        }
    }

    private BestHls ValidateMedia(Uri origin,string body,BestHls? master)
    {
        var lines = body.TrimStart('\uFEFF').Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        if (lines.FirstOrDefault() != "#EXTM3U") throw new FormatException("Svaret er ikke HLS.");
        if (lines.Any(l => l.StartsWith("#EXT-X-KEY:") && l != "#EXT-X-KEY:METHOD=NONE"))
            throw new FormatException("Krypteret HLS-variant.");
        if (!lines.Contains("#EXT-X-ENDLIST")) throw new FormatException("HLS uden afsluttet videoliste.");
        string Absolute(string value)
        {
            if (!Uri.TryCreate(origin,value,out var target) || !IsAllowedStreamHost(target.AbsoluteUri))
                throw new FormatException("HLS-segment eller medie på anden vært.");
            return target.AbsoluteUri;
        }
        int segments = 0, durations = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("#EXTINF:")) durations++;
            if (!lines[i].StartsWith('#'))
            {
                lines[i] = Absolute(lines[i]);
                segments++;
            }
            else if (lines[i].Contains("URI="))
            {
                if (!lines[i].Contains("URI=\"")) throw new FormatException("Ugyldig HLS-ressource.");
                lines[i] = Regex.Replace(lines[i],"URI=\"([^\"]+)\"",m => "URI=\"" + Absolute(m.Groups[1].Value) + "\"");
            }
        }
        if (segments == 0 || durations != segments) throw new FormatException("Ufuldstændig liste over HLS-segmenter.");
        return master ?? new BestHls(string.Join("\n",lines)+"\n",0,0);
    }

    private async Task<BestHls> ResolvePlaylist(Uri url,CancellationToken token)
    {
        var body = await Read(url.AbsoluteUri,token).ConfigureAwait(false);
        if (!body.TrimStart('\uFEFF').StartsWith("#EXTM3U")) throw new FormatException("HLS-link returnerede ikke en playliste.");
        if (body.Contains("#EXT-X-SESSION-KEY")) throw new FormatException("HLS-master med sessionsnøgle.");
        if (!body.Contains("#EXT-X-STREAM-INF:")) return ValidateMedia(url,body,null);
        var best = BestHls.Parse(url,body,IsAllowedStreamHost)
            ?? throw new FormatException("HLS-master uden læsbar opløsning eller bitrate.");
        var variant = new Uri(best.Playlist.TrimEnd().Split('\n').Last().Trim());
        return ValidateMedia(variant,await Read(variant.AbsoluteUri,token).ConfigureAwait(false),best);
    }

    private async Task<(StreamResolution Result,MediaItemInfo? Item,BestHls? Best)> Find(string id,CancellationToken token)
    {
        if (!Valid(id)) return (StreamResolution.Fail("Ugyldigt film-id."),null,null);
        var page = new Uri(Root+"movie/"+id);
        var raw = await Read(page.AbsoluteUri,token).ConfigureAwait(false);
        var html = Clean(raw);
        var title = Regex.Match(html,@"(?is)<title\b[^>]*>(.*?)</title>",RegexOptions.None,TimeSpan.FromSeconds(1)).Groups[1].Value;
        title = WebUtility.HtmlDecode(title).Trim();
        var year = Regex.Match(title,@"\((\d{4})\)");
        title = Regex.Replace(title,@"(?i)^Watch\s+|\s+\(\d{4}\).*|\s+\|.*","").Trim();
        if (title.Length is 0 or > 200) title = id.Replace('-',' ');
        var candidates = new HashSet<Uri>();
        var reasons = new HashSet<string>();
        void Collect(Uri origin,string content,string cleaned)
        {
            foreach (var src in MediaSources(cleaned,content))
            {
                if (!Uri.TryCreate(origin,src,out var u) || !u.AbsolutePath.EndsWith(".m3u8",StringComparison.OrdinalIgnoreCase)) continue;
                if (IsAllowedStreamHost(u.AbsoluteUri)) candidates.Add(u);
                else reasons.Add("HLS-link på anden vært eller uden HTTPS");
            }
        }
        // StreamIMDB also embeds a background trailer. Its URL and scripts
        // must never be treated as a movie or an external movie provider.
        var movieFrame = Regex.Match(html,
            """<iframe\s(?=[^>]{0,4096}?(?<![\w-])id\s*=\s*["']cbMoviePlayer["'])[^>]{0,4096}>""",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
        if (!movieFrame.Success) Collect(page,raw,html);
        if (candidates.Count == 0)
        {
            var frames = movieFrame.Success
                ? Links(movieFrame.Value,"""\sdata-src\s*=\s*["']([^"']+)["']""")
                    .Concat(Links(movieFrame.Value,"""\ssrc\s*=\s*["']([^"']+)["']""")).Take(1)
                : Links(html,"""<iframe\s[^>]{0,2048}?(?<![\w-])(?:data-)?src\s*=\s*["']([^"']+)["']""").Distinct().Take(3);
            foreach (var frame in frames)
            {
                if (!Uri.TryCreate(page,frame,out var player)) continue;
                if (!IsAllowedStreamHost(player.AbsoluteUri)) { reasons.Add("Ekstern iframe"); continue; }
                if (!Regex.IsMatch(player.AbsolutePath,@"^/(embed|player|watch)(/|$)")) { reasons.Add("Ukendt iframe"); continue; }
                var embedded = await Read(player.AbsoluteUri,token).ConfigureAwait(false);
                Collect(player,embedded,Clean(embedded));
                if (candidates.Count == 0 && reasons.Count == 0)
                {
                    if (Regex.IsMatch(embedded,@"(?i)<iframe\b",RegexOptions.None,TimeSpan.FromSeconds(1)))
                        reasons.Add("Filmafspilleren indlæser endnu en iframe uden direkte HLS");
                    else if (embedded.Contains(".m3u8",StringComparison.OrdinalIgnoreCase))
                        reasons.Add("Filmafspilleren nævner M3U8 i ukendt format");
                    else reasons.Add("Filmafspilleren er hentet, men indeholder ingen direkte HLS-adresse");
                }
            }
        }
        foreach (var u in candidates.Take(8))
        {
            BestHls best;
            try { best = await ResolvePlaylist(u,token).ConfigureAwait(false); }
            catch (FormatException e) { reasons.Add(e.Message); continue; }
            catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            { reasons.Add("HLS-link udløbet eller ikke fundet"); continue; }
            return (StreamResolution.Ok(u.AbsoluteUri),new MediaItemInfo {
                Provider = ProviderKey, ItemId = id, Title = title, Height = best.Height, Kbps = best.Kbps,
                Year = year.Success ? int.Parse(year.Groups[1].Value) : null,
                DirectStreamUrl = u.AbsoluteUri, UseRedirectEndpoint = false
            },best);
        }
        if (reasons.Count == 0) reasons.Add(raw.Contains(".m3u8",StringComparison.OrdinalIgnoreCase)
            ? "M3U8 nævnt i ukendt format" : "Ingen HLS-adresse i filmsidens HTML eller afspillerdata");
        return (StreamResolution.Fail(string.Join(" · ",reasons)),null,null);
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
