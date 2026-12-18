using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;

public sealed class SourceMetadata
{
    public Dictionary<string,List<string>> Fields { get; set; } = new();
    public Dictionary<string,string> Actors { get; set; } = new();
    public string Logo { get; set; } = "";
    public string Plot { get; set; } = "";
    public int? Year { get; set; }

    internal static string Clean(string value) => WebUtility.HtmlDecode(Regex.Replace(value, "<[^>]{1,400}>", " "))
        .Replace("\u00a0"," ").Trim();

    internal void FillFrom(SourceMetadata? other)
    {
        if (other == null) return;
        if (string.IsNullOrWhiteSpace(Plot)) Plot = other.Plot;
        Year ??= other.Year;
        foreach (var tag in new[]{"genre","mpaa","outline","studio","country"})
            if (!Fields.ContainsKey(tag) && other.Fields.TryGetValue(tag,out var list))
                Fields[tag] = new List<string>(list);
    }

    // Only inspect metadata belonging to this item. Never borrow a plot or
    // age restriction from related titles, trailers or the next episode.
    private void ReadDetails(JsonElement root)
    {
        static IEnumerable<string> Texts(JsonElement v, int depth = 0)
        {
            if (depth > 6) yield break;
            if (v.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                var text = Clean(v.ToString());
                if (text.Length != 0) yield return text;
            }
            else if (v.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in v.EnumerateArray())
                    foreach (var text in Texts(element,depth+1)) yield return text;
            }
            else if (v.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[]{"da-DK","da","dan","age","minimumAge","value","text","label","displayName","title","name","rating","description","long","short","items","default"})
                foreach (var field in v.EnumerateObject())
                {
                    if (!field.Name.Equals(key,StringComparison.OrdinalIgnoreCase)) continue;
                    var values = Texts(field.Value,depth+1).ToList();
                    if (values.Count == 0) continue;
                    foreach (var text in values) yield return text;
                    yield break;
                }
            }
        }
        var layers = new List<JsonElement>{root};
        foreach (var prop in root.EnumerateObject())
            if (prop.Value.ValueKind == JsonValueKind.Object && prop.Name.ToLowerInvariant() is
                ("customfields" or "metadata" or "details" or "descriptions" or "classification" or "programinfo"))
                layers.Add(prop.Value);

        IEnumerable<string> Values(params string[] names)
        {
            foreach (var name in names)
            foreach (var layer in layers)
            foreach (var prop in layer.EnumerateObject())
                if (prop.Name.Equals(name,StringComparison.OrdinalIgnoreCase))
                    foreach (var val in Texts(prop.Value)) yield return val;
        }
        Plot = Values("longDescription","fullDescription","description","synopsis","programDescription","longSynopsis","long","summary","shortDescription","shortSynopsis","short")
            .FirstOrDefault() ?? Plot;
        var genres = Values("genres","genre","genreNames","genreName","programGenres","programGenre","primaryGenre","subGenres")
            .SelectMany(x => x.Split(new[]{';','|'}, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(x => x.Length <= 100 && x.Any(char.IsLetter) && !Guid.TryParse(x,out _))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (genres.Count > 0) Fields["genre"] = genres;
        foreach (var age in Values("ageRating","ageRatings","parentalRating","ageLimit","minimumAge","contentRating","ageRestriction","ageClassification","parentalGuidance","ageGroupRating"))
        {
            if (age.Length > 60 || age.Equals("false",StringComparison.OrdinalIgnoreCase)) continue;
            var match = Regex.Match(age,@"^(?:DK[- ]?)?(\d{1,2})\s*(?:\+|år)?$",RegexOptions.IgnoreCase);
            if (match.Success && int.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture)>21) continue;
            Fields["mpaa"] = new() {match.Success ? match.Groups[1].Value + " år" : age};
            break;
        }
    }

    internal static SourceMetadata Read(JsonElement root)
    {
        var m = new SourceMetadata();
        JsonElement Get(JsonElement node, params string[] keys)
        {
            if (node.ValueKind == JsonValueKind.Object)
                foreach (var key in keys)
                    if (node.TryGetProperty(key, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.False)
                        && !string.IsNullOrWhiteSpace(v.ToString()) && v.ToString() != "[]") return v;
            return default;
        }
        string Value(JsonElement node) => node.ValueKind switch
        {
            JsonValueKind.Object => Value(Get(node,"name","title","label","displayName","value","text","da","person","url")),
            JsonValueKind.Number or JsonValueKind.String => Clean(node.ToString()),
            _ => ""
        };
        IEnumerable<JsonElement> Many(JsonElement node) => node.ValueKind == JsonValueKind.Array ? node.EnumerateArray().ToArray() : new[] {node};
        string First(params string[] keys) => Value(Get(root,keys));
        void Add(string tag, string value)
        {
            if (value.Length == 0) return;
            if (!m.Fields.TryGetValue(tag,out var list)) m.Fields[tag] = list = new();
            if (!list.Contains(value,StringComparer.OrdinalIgnoreCase)) list.Add(value);
        }
        void ListField(string tag, params string[] keys)
        {
            foreach (var entry in Many(Get(root,keys))) Add(tag,Value(entry));
        }
        m.Plot = First("longDescription","description","synopsis","summary","shortDescription");
        Add("outline",First("shortDescription","shortSynopsis"));
        Add("originaltitle",First("originalTitle","originalName"));
        Add("tagline",First("tagline"));
        m.ReadDetails(root);

        ListField("tag","tags","keywords","topics");
        ListField("country","productionCountries","countries","productionCountry","countryOfOrigin","country");
        ListField("studio","productionCompanies","productionCompany","studios","studio");
        ListField("director","directors","director");
        ListField("credits","writers","screenwriters","writer");
        ListField("producer","producers","producer");
        foreach (var key in new[]{"releaseYear","productionYear","year","originalReleaseYear"})
            if (int.TryParse(First(key),out var year) && year is >= 1888 and <= 2100) { m.Year = year; break; }
        var date = First("releaseDate","originalReleaseDate","premiereDate","firstBroadcastDate","airDate","originalAirDate");
        if (date.Length >= 10 && DateOnly.TryParseExact(date[..10],"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var d))
        {
            Add("premiered",date[..10]);
            m.Year ??= d.Year;
        }
        foreach (var (key, divisor) in new[]{("durationInMinutes",1d),("durationInSeconds",60d),("durationInMilliseconds",60000d),("durationMs",60000d),("duration",60d)})
        {
            var durationText = First(key);
            if (durationText.StartsWith("PT",StringComparison.Ordinal))
            {
                try
                {
                    var span = System.Xml.XmlConvert.ToTimeSpan(durationText);
                    if (span.TotalMinutes > 0 && span.TotalMinutes <= 1440)
                    {
                        Add("runtime",Math.Max(1,Math.Round(span.TotalMinutes)).ToString(CultureInfo.InvariantCulture));
                        break;
                    }
                }
                catch (Exception ex) when (ex is FormatException or OverflowException) { }
            }
            if (!double.TryParse(durationText, NumberStyles.Float,CultureInfo.InvariantCulture,out var length)) continue;
            var minutes = length / divisor;
            if (minutes > 0 && minutes <= 1440) { Add("runtime",Math.Max(1,Math.Round(minutes)).ToString(CultureInfo.InvariantCulture)); break; }
        }
        foreach (var key in new[]{"cast","actors","credits","contributors","participants"})
        foreach (var person in Many(Get(root,key)))
        {
            var name = Value(person);
            if (name.Length == 0) continue;
            var job = Value(Get(person,"job","function","roleType","type","role")).ToLowerInvariant();
            if (job is "director" or "instruktør" or "instruktion") Add("director",name);
            else if (job is "writer" or "screenwriter" or "manuskript") Add("credits",name);
            else if (job is "producer" or "producent") Add("producer",name);
            else if (key is "cast" or "actors" || job is "actor" or "skuespiller" or "medvirkende" or "host" or "vært")
            {
                var role = Value(Get(person,"character","characterName","roleName"));
                if (role == "" && key is ("cast" or "actors") && job != "actor") role = Value(Get(person,"role"));
                m.Actors[name] = role;
            }
        }
        var ids = Get(root,"externalIds","providerIds");
        var imdb = First("imdbId","imdbID");
        if (imdb == "") imdb = Value(Get(ids,"imdb","imdbId"));
        if (Regex.IsMatch(imdb,@"^tt[0-9]{5,12}$")) Add("imdbid",imdb);
        var tmdb = First("tmdbId","tmdbID");
        if (tmdb == "") tmdb = Value(Get(ids,"tmdb","tmdbId"));
        if (Regex.IsMatch(tmdb,@"^[1-9][0-9]{0,10}$")) Add("tmdbid",tmdb);
        if (double.TryParse(First("imdbRating","userRating"),NumberStyles.Float,CultureInfo.InvariantCulture,out var rating) && rating is > 0 and <= 10)
            Add("rating",rating.ToString(CultureInfo.InvariantCulture));
        m.Logo = Value(Get(Get(root,"images"),"logo","clearlogo","titleLogo"));
        return m;
    }
}
