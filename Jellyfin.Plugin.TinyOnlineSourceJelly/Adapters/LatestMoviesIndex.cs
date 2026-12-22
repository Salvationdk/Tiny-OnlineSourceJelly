using System.Xml.Linq;
using System.Text.Json;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;

public sealed record LatestEpisode(int Id,int Season,int Number,string Title,string Plot,string Aired,int Runtime,string Still);
public sealed record LatestFilm(int Id,string Title,string Year,string Rating,bool Detail,bool Latest,bool Search = false,
    bool Series = false,string Plot = "",string Genres = "",string Poster = "",string Original = "",string Language = "",string Premiere = "",LatestEpisode[]? Episodes = null);

internal static class LatestMoviesIndex
{
    private static readonly SemaphoreSlim Gate = new(1,1);
    public static async Task<LatestFilm[]> ReadAsync(string path,CancellationToken token)
    {
        if (!File.Exists(path)) return [];
        return JsonSerializer.Deserialize<LatestFilm[]>(await File.ReadAllTextAsync(path,token).ConfigureAwait(false)) ?? [];
    }

    public static async Task<LatestFilm[]> MergeAsync(string path,LatestFilm[] incoming,CancellationToken token,bool replaceLatest = false,string? output = null,bool updateNfo = true,bool cleanup = false,HashSet<(bool,int)>? removed = null,bool incremental = false)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var index = (await ReadAsync(path,token).ConfigureAwait(false)).ToDictionary(x => (x.Series,x.Id));
            if (replaceLatest && incoming.Length > 0 && incoming.All(x => x is { Id: > 0, Latest: true } &&
                !string.IsNullOrWhiteSpace(x.Title) && x.Title.Length <= 240 && x.Year is { Length: <= 4 } && x.Rating is { Length: <= 5 }))
                foreach (var key in index.Keys.ToArray()) index[key] = index[key] with { Latest = false };
            foreach (var item in incoming)
            {
                if (item == null || item.Id < 1 || string.IsNullOrWhiteSpace(item.Title) || item.Title.Length > 240 ||
                    item.Year is not { Length: <= 4 } || item.Rating is not { Length: <= 5 }) continue;
                index.TryGetValue((item.Series,item.Id),out var prior);
                index[(item.Series,item.Id)] = item with {
                    Episodes = item.Series ? (prior?.Episodes ?? []).Concat(item.Episodes ?? []).Where(x=>x is { Id: > 0, Season: >= 0 and <= 999, Number: >= 1 and <= 9999 }).GroupBy(x=>(x.Season,x.Number)).Select(g=>g.Last()).ToArray() : null,
                    Plot = Keep(item.Plot,prior?.Plot,6000), Genres = Keep(item.Genres,prior?.Genres,500),
                    Poster = Keep(item.Poster,prior?.Poster,128), Original = Keep(item.Original,prior?.Original,240),
                    Language = Keep(item.Language,prior?.Language,24), Premiere = Keep(item.Premiere,prior?.Premiere,10),
                    Search = item.Search || prior?.Search == true, Detail = item.Detail || prior?.Detail == true, Latest = item.Latest || prior?.Latest == true,
                    Year = item.Year.Length == 0 ? prior?.Year ?? "" : item.Year,
                    Rating = item.Rating.Length == 0 ? prior?.Rating ?? "" : item.Rating
                };
            }
            if (cleanup && removed != null && !string.IsNullOrWhiteSpace(output))
                foreach (var key in removed)
                    if (index.TryGetValue(key,out var old))
                    {
                        Export(output,old,false,true);
                        index.Remove(key);
                    }
            if (!string.IsNullOrWhiteSpace(output))
            {
                foreach (var folder in new[] { "Film","Serier" }) SafeFolder(output,folder);
                var changed = incremental ? incoming.Where(x=>x!=null).Select(x=>(x.Series,x.Id)).ToHashSet() : null;
                foreach (var movie in index.Values)
                {
                    token.ThrowIfCancellationRequested();
                    if (changed!=null && !changed.Contains((movie.Series,movie.Id))) continue;
                    Export(output,movie,updateNfo,false);
                    if (movie.Series)
                        foreach (var ep in movie.Episodes ?? []) WriteEpisode(output,movie,ep,updateNfo);
                }
            }
            var movies = index.Values.OrderByDescending(x => x.Year).ThenBy(x => x.Title).ToArray();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            await File.WriteAllTextAsync(temp,JsonSerializer.Serialize(movies),token).ConfigureAwait(false);
            File.Move(temp,path,true);
            return movies;
        }
        finally { Gate.Release(); }
    }

    private static string Keep(string? value,string? prior,int max) =>
        string.IsNullOrWhiteSpace(value) || value.Length > max ? prior ?? "" : value;

    private static string SafeFolder(string output,params string[] parts)
    {
        var path = Path.GetFullPath(output);
        foreach (var part in new[] { "123MoviesPlay" }.Concat(parts))
        {
            path = Path.Combine(path,part);
            if (new DirectoryInfo(path).LinkTarget != null) throw new IOException("Symbolsk link i 123MoviesPlay.");
            Directory.CreateDirectory(path);
        }
        return path;
    }

    private static void Export(string output,LatestFilm film,bool update,bool remove)
    {
        var dir = SafeFolder(output,film.Series ? "Serier" : "Film","tmdb-"+film.Id);
        var path = Path.Combine(dir,film.Series ? "tvshow.nfo" : "movie.nfo");
        var marker = "<!-- TinyOnlineSourceJelly 123MoviesPlay " + film.Id + " -->";
        if (new FileInfo(path).LinkTarget != null) return;
        if (File.Exists(path))
        {
            if (!update && !remove) return;
            using var reader = File.OpenText(path);
            if (reader.ReadLine() != marker) return;
        }
        if (remove)
        {
            File.Delete(path);
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            return;
        }
        var root = new XElement(film.Series ? "tvshow" : "movie",
            new XElement("uniqueid",new XAttribute("type","tmdb"),new XAttribute("default","true"),film.Id));
        void Add(string name,string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) root.Add(new XElement(name,new string(value.Where(System.Xml.XmlConvert.IsXmlChar).ToArray())));
        }
        Add("title",film.Title); Add("originaltitle",film.Original); Add("plot",film.Plot);
        Add("year",film.Year); Add("premiered",film.Premiere); Add("rating",film.Rating);
        Add("language",film.Language);
        foreach (var genre in (film.Genres ?? "").Split('|',StringSplitOptions.RemoveEmptyEntries)) Add("genre",genre);
        if (System.Text.RegularExpressions.Regex.IsMatch(film.Poster ?? "",@"^/[a-zA-Z0-9_-]+\.(jpg|png|webp)$"))
            Add("thumb","https://image.tmdb.org/t/p/w500"+film.Poster);
        var xml = marker+"\n"+root;
        if (File.Exists(path) && File.ReadAllText(path)==xml) return;
        var temp = path+"."+Guid.NewGuid().ToString("N");
        try { File.WriteAllText(temp,xml); File.Move(temp,path,true); }
        finally { File.Delete(temp); }
    }

    private static void WriteEpisode(string output,LatestFilm show,LatestEpisode ep,bool update)
    {
        var dir = SafeFolder(output,"Serier","tmdb-"+show.Id,$"Season {ep.Season:00}");
        var file = Path.Combine(dir,$"S{ep.Season:00}E{ep.Number:00}.nfo");
        var marker = $"<!-- TinyOnlineSourceJelly 123MoviesPlay {show.Id} {ep.Season} {ep.Number} -->";
        if (new FileInfo(file).LinkTarget != null) return;
        if (File.Exists(file))
        {
            if (!update) return;
            using var reader = File.OpenText(file);
            if (reader.ReadLine()!=marker) return;
        }
        static string Text(string? text,int max) => new string((text??"").Where(System.Xml.XmlConvert.IsXmlChar).Take(max).ToArray());
        var root = new XElement("episodedetails",
            new XElement("title",Text(ep.Title,300)),new XElement("showtitle",Text(show.Title,240)),
            new XElement("season",ep.Season),new XElement("episode",ep.Number),
            new XElement("uniqueid",new XAttribute("type","tmdb"),new XAttribute("default","true"),ep.Id));
        if (!string.IsNullOrEmpty(ep.Plot)) root.Add(new XElement("plot",Text(ep.Plot,6000)));
        if (ep.Runtime>0) root.Add(new XElement("runtime",ep.Runtime));
        if (DateOnly.TryParseExact(ep.Aired,"yyyy-MM-dd",out _)) root.Add(new XElement("aired",ep.Aired));
        if (System.Text.RegularExpressions.Regex.IsMatch(ep.Still??"",@"^/[a-zA-Z0-9_-]+\.(jpg|png|webp)$"))
            root.Add(new XElement("thumb","https://image.tmdb.org/t/p/w500"+ep.Still));
        var xml=marker+"\n"+root;
        if (File.Exists(file) && File.ReadAllText(file)==xml) return;
        var temp=file+"."+Guid.NewGuid().ToString("N");
        try { File.WriteAllText(temp,xml); File.Move(temp,file,true); }
        finally { File.Delete(temp); }
    }

    private static readonly HttpClient Video = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 3_000_000 };
    internal static bool Allowed(string url) => url.Length < 1024 && System.Text.RegularExpressions.Regex.IsMatch(url,
        @"\Ahttps://moon\.goldenkite\.top/vd/[A-Za-z0-9_=-]{12,256}/index-s[0-9]{3,4}p-v1-a1\.m3u8\?s=[A-Za-z0-9._=-]{1,256}\z");

    internal static bool ValidPlaylist(string text)
    {
        if (!text.StartsWith("#EXTM3U") || !text.Contains("#EXT-X-ENDLIST") || text.Contains("#EXT-X-KEY")) return false;
        int count = 0, times = 0;
        foreach (var line in text.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("#EXTINF:")) times++;
            string target = line;
            if (line.StartsWith("#EXT-X-MAP:"))
                target = System.Text.RegularExpressions.Regex.Match(line,"URI=\"([^\"]+)\"").Groups[1].Value;
            else if (line.StartsWith('#'))
            {
                if (line.Contains("URI=",StringComparison.OrdinalIgnoreCase)) return false;
                continue;
            }
            else count++;
            if (!Uri.TryCreate(target,UriKind.Absolute,out var uri) || uri.Scheme!="https" ||
                uri.Host is not ("olivewave.top" or "mistyleaf.top" or "fastlamp.top" or "rapidbrook.top" or "trueatom.top" or "moon.goldenkite.top") ||
                !uri.IsDefaultPort || uri.UserInfo.Length!=0 || target.Contains('\\')) return false;
        }
        return count > 0 && times == count;
    }

    private static async Task<int> Check(string url,CancellationToken token)
    {
        if (!Allowed(url)) return -1;
        try
        {
            using var response = await Video.GetAsync(url,token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return (int)response.StatusCode;
            var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (!ValidPlaylist(text)) return -2;
            var segment = text.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).First(x => !x.StartsWith('#'));
            using var request = new HttpRequestMessage(HttpMethod.Get,segment);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0,63);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            using var part = await Video.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false);
            if (!part.IsSuccessStatusCode) return -3;
            await using var stream = await part.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = new byte[16];
            if (await stream.ReadAtLeastAsync(bytes,8,false,timeout.Token).ConfigureAwait(false)<8) return -3;
            return System.Text.Encoding.ASCII.GetString(bytes,4,4) is "styp" or "moof" or "sidx" or "ftyp" or "emsg" ? 200 : -3;
        }
        catch (Exception e) when ((e is HttpRequestException or IOException or OperationCanceledException) && !token.IsCancellationRequested) { return 0; }
    }

    internal static bool ValidKey(string key) => System.Text.RegularExpressions.Regex.IsMatch(key,
        @"\A[1-9]\d{0,8}(?::(?:0|[1-9]\d{0,2}):[1-9]\d{0,3})?\z");

    internal static IEnumerable<(string Key,string File,string Marker,string Title)> Targets(
        LatestFilm film,string output,IEnumerable<string>? requested)
    {
        var id = film.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var folder = "tmdb-"+id;
        if (!film.Series)
        {
            if (requested == null && !File.Exists(Path.Combine(output,"123MoviesPlay","Film",folder,"movie.strm"))) yield break;
            if (requested != null && !requested.Contains(id)) yield break;
            var dir = SafeFolder(output,"Film",folder);
            yield return (id,Path.Combine(dir,"movie.strm"),Path.Combine(dir,".tiny123"),film.Title);
            yield break;
        }
        if (requested != null)
        {
            foreach (var key in requested.Where(k => k.StartsWith(id+":",StringComparison.Ordinal) && ValidKey(k)))
            {
                var parts=key.Split(':');
                var season=parts[1].PadLeft(2,'0');
                var name="S"+season+"E"+parts[2].PadLeft(2,'0');
                var dir=SafeFolder(output,"Serier",folder,"Season "+season);
                yield return (key,Path.Combine(dir,name+".strm"),Path.Combine(dir,".tiny123-"+name),film.Title+" "+name);
            }
            yield break;
        }
        if (!Directory.Exists(Path.Combine(output,"123MoviesPlay","Serier",folder))) yield break;
        var show=SafeFolder(output,"Serier",folder);
        foreach (var seasonDir in Directory.EnumerateDirectories(show,"Season *"))
        {
            if (new DirectoryInfo(seasonDir).LinkTarget != null) continue;
            foreach (var episode in Directory.EnumerateFiles(seasonDir,"S*E*.strm"))
            {
                var name=Path.GetFileNameWithoutExtension(episode);
                var match=System.Text.RegularExpressions.Regex.Match(name,@"^S(\d{2,3})E(\d{2,4})$");
                if (!match.Success || Path.GetFileName(seasonDir)!="Season "+match.Groups[1].Value) continue;
                yield return ("",episode,Path.Combine(seasonDir,".tiny123-"+name),film.Title+" "+name);
            }
        }
    }

    internal static async Task<string[]> Streams(string path,string output,Dictionary<string,string>? links,bool cleanup,CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(output) || !File.Exists(path)) return [];
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var results = new List<string>();
            foreach (var film in await ReadAsync(path,token).ConfigureAwait(false))
            foreach (var (key,file,marker,title) in Targets(film,output,links?.Keys))
            {
                if (new FileInfo(file).LinkTarget != null || new FileInfo(marker).LinkTarget != null) continue;
                static string Stamp(string value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
                var exists = File.Exists(file);
                if (!exists && links == null) continue;
                if (exists && (!File.Exists(marker) || new FileInfo(file).Length > 4096 ||
                    File.ReadAllText(marker)!=Stamp(File.ReadAllText(file))))
                { results.Add(title+" · eksisterende fil beskyttet"); continue; }
                var url = links == null ? File.ReadAllText(file) : links[key];
                var status = await Check(url,token).ConfigureAwait(false);
                if (status == 200 && links != null)
                {
                    var temp = file+"."+Guid.NewGuid().ToString("N");
                    try { File.WriteAllText(temp,url); File.Move(temp,file,true); }
                    finally { File.Delete(temp); }
                    File.WriteAllText(marker,Stamp(url));
                }
                // A failed signed URL cannot establish that the title left the catalog.
                var message = status switch { 200 => "stream klar", 401 or 403 or 404 or 410 => "link skal fornyes (HTTP "+status+")", -1 => "ukendt linkformat", -2 => "ukendt playliste", -3 => "videosegment kunne ikke læses", 0 => "netværksfejl", _ => "HTTP "+status };
                results.Add(title+" · "+message);
            }
            return results.ToArray();
        }
        finally { Gate.Release(); }
    }
}
