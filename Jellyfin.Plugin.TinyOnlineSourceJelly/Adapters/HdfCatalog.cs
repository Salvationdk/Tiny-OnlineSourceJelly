using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;

// A film page is not evidence that a playable stream exists. Keep this
// catalog independent of the exporter and the DR credentials and cookies.
public sealed record HdfTitle(string Id, string Title, string Kind = "Film", string Year = "");
public sealed record HdfListing(HdfTitle[] Movies, DateTimeOffset? Updated, string Warning);

public static class HdfCatalog
{
    private static readonly Regex Link = new(
        """<a\b[^>]{0,2048}?\s+href\s*=\s*["'](?:https://hdfmovies\.com)?/movies/(?<slug>[a-z0-9_%.-]+)-F(?<id>[0-9]{1,12})S/?(?:[?#][^"']*)?["'][^>]*>(?<text>.*?)</a\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant,TimeSpan.FromSeconds(2));

    public static HdfTitle[] Parse(string html)
    {
        var movies = new Dictionary<string,HdfTitle>();
        var titleCase = CultureInfo.GetCultureInfo("en-US").TextInfo;
        var clean = Regex.Replace(html,@"(?is)<(script|style)\b[^>]*>.*?</\1\s*>|<!--.*?-->"," ",RegexOptions.None,TimeSpan.FromSeconds(1));
        foreach (Match m in Link.Matches(clean))
        {
            var id = m.Groups["id"].Value;
            var slug = m.Groups["slug"].Value;
            if (slug.Length > 220) continue;
            var label = WebUtility.HtmlDecode(Regex.Replace(m.Groups["text"].Value,"<[^>]*>", " ",RegexOptions.None,TimeSpan.FromMilliseconds(100)));
            label = Regex.Replace(label,@"\s+"," ").Trim();
            label = Regex.Replace(label,@"(?i)\s+FILME$","").Trim();
            if (label.Length is < 1 or > 180 || !label.Any(char.IsLetter) ||
                label.Contains("Watch Movie",StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(label,@"(?i)^(HD|CAM|SD|Watch|Play|FILME|Watch Now)$"))
            {
                if (movies.ContainsKey(id)) continue;
                label = titleCase.ToTitleCase(Uri.UnescapeDataString(slug).Replace('-',' ').Replace('_',' ').Trim());
            }
            if (label.Length > 0) movies[id] = new(id,label);
        }
        return movies.Values.OrderBy(x => x.Title,StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static readonly ListingCache Home = new("https://hdfmovies.com/home-fmovies/",Parse);
    public static Task<HdfListing> ReadAsync(bool refresh,CancellationToken token) => Home.ReadAsync(refresh,token);
}

public static class FMoviesCatalog
{
    private static readonly ListingCache Home = new("https://fmovies24.click/home/",Parse);
    public static Task<HdfListing> ReadAsync(bool refresh,CancellationToken token) => Home.ReadAsync(refresh,token);

    private static readonly Regex Entry = new(
        """<a\s[^>]{0,2048}?(?<![\w-])href\s*=\s*["'](?:https://fmovies24\.click)?/(?:movies/(?<slug>[a-z0-9_%.-]{1,220})-(?<year>\d{4})-V(?<id>\d{1,12})S|serie/(?<id>\d{1,12})/(?<slug>[a-z0-9_%.-]{1,220}))/?(?:[?#][^"']*)?["'][^>]*>(?<text>.*?)</a\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant,TimeSpan.FromSeconds(2));

    public static HdfTitle[] Parse(string html)
    {
        var items = new Dictionary<string,HdfTitle>();
        var clean = Regex.Replace(html,@"(?is)<(script|style)\b[^>]*>.*?</\1\s*>|<!--.*?-->"," ",RegexOptions.None,TimeSpan.FromSeconds(1));
        foreach (Match match in Entry.Matches(clean))
        {
            var year = match.Groups["year"].Value;
            var kind = year.Length == 0 ? "Serie" : "Film";
            var id = kind + "-" + match.Groups["id"].Value;
            var body = match.Groups["text"].Value;
            var heading = Regex.Match(body,@"(?is)<h[1-6]\b[^>]*>(.*?)</h[1-6]>",RegexOptions.None,TimeSpan.FromMilliseconds(100));
            var title = WebUtility.HtmlDecode(Regex.Replace(heading.Success ? heading.Groups[1].Value : body,
                "<[^>]*>"," ",RegexOptions.None,TimeSpan.FromMilliseconds(100)));
            title = Regex.Replace(title,@"\s+"," ").Trim();
            if (!heading.Success)
            {
                title = Regex.Replace(title,@"(?i)\s+(MOVIE|SERIE)$","").Trim();
                if (year.Length > 0 && title.StartsWith(year+" ",StringComparison.Ordinal)) title = title[5..];
            }
            if (title.Length is < 1 or > 180 || !title.Any(char.IsLetter) ||
                title.Contains("Watch Movie",StringComparison.OrdinalIgnoreCase) || title is "HD" or "MOVIE" or "SERIE")
            {
                if (items.ContainsKey(id)) continue;
                title = CultureInfo.GetCultureInfo("en-US").TextInfo.ToTitleCase(
                    Uri.UnescapeDataString(match.Groups["slug"].Value).Replace('-',' ').Replace('_',' ').Trim());
            }
            if (title.Length > 0 && (!items.ContainsKey(id) || heading.Success))
                items[id] = new(id,title,kind,year);
        }
        return items.Values.OrderBy(x => x.Title,StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

internal sealed class ListingCache(string address, Func<string,HdfTitle[]> parse)
{
    private readonly SemaphoreSlim Gate = new(1,1);
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4_000_000 };
    private HdfListing current = new([],null,"");
    private DateTimeOffset lastAttempt;
    public async Task<HdfListing> ReadAsync(bool refresh,CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (now-lastAttempt < TimeSpan.FromMinutes(1) ||
                (!refresh && current.Updated.HasValue && now-current.Updated.Value < TimeSpan.FromHours(6))) return current;
            lastAttempt = now;
            using var request = new HttpRequestMessage(HttpMethod.Get,address);
            request.Headers.UserAgent.ParseAdd("TinyOnlineSourceJelly/1.0 (+https://github.com/Salvationdk/Tiny-OnlineSourceJelly)");
            request.Headers.Accept.ParseAdd("text/html");
            using var response = await Client.SendAsync(request,token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
                return current = current with { Warning = "Omdirigering afvist. Ingen eksterne sider åbnet." };
            response.EnsureSuccessStatusCode();
            var movies = parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            if (movies.Length == 0) return current = current with { Warning = "Ingen genkendelige titler i sideindholdet." };
            return current = new(movies,now,"");
        }
        catch (Exception ex) when (ex is HttpRequestException or RegexMatchTimeoutException || (ex is OperationCanceledException && !token.IsCancellationRequested))
        {
            return current = current with { Warning = "Filmoversigten kunne ikke hentes." };
        }
        finally { Gate.Release(); }
    }
}
