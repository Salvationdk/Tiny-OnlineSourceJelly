using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;

// A film page is not evidence that a playable stream exists. Keep this
// catalog independent of the exporter and the DR credentials and cookies.
public sealed record HdfTitle(string Id, string Title);
public sealed record HdfListing(HdfTitle[] Movies, DateTimeOffset? Updated, string Warning);

public static class HdfCatalog
{
    private static readonly SemaphoreSlim Gate = new(1,1);
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4_000_000 };
    private static HdfListing current = new([],null,"");
    private static DateTimeOffset lastAttempt;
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

    public static async Task<HdfListing> ReadAsync(bool refresh,CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (now-lastAttempt < TimeSpan.FromMinutes(1) ||
                (!refresh && current.Updated.HasValue && now-current.Updated.Value < TimeSpan.FromHours(6))) return current;
            lastAttempt = now;
            using var request = new HttpRequestMessage(HttpMethod.Get,"https://hdfmovies.com/home-fmovies/");
            request.Headers.UserAgent.ParseAdd("TinyOnlineSourceJelly/1.0 (+https://github.com/Salvationdk/Tiny-OnlineSourceJelly)");
            request.Headers.Accept.ParseAdd("text/html");
            using var response = await Client.SendAsync(request,token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
                return current = current with { Warning = "Omdirigering afvist. Ingen eksterne sider åbnet." };
            response.EnsureSuccessStatusCode();
            var movies = Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            if (movies.Length == 0) return current = current with { Warning = "Ingen genkendelige filmtitler i sideindholdet." };
            return current = new(movies,now,"");
        }
        catch (Exception ex) when (ex is HttpRequestException or RegexMatchTimeoutException || (ex is OperationCanceledException && !token.IsCancellationRequested))
        {
            return current = current with { Warning = "Filmoversigten kunne ikke hentes." };
        }
        finally { Gate.Release(); }
    }
}
