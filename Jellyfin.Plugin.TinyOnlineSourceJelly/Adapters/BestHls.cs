namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;

using System.Text.RegularExpressions;

internal sealed record BestHls(string Playlist, int Height, long Kbps)
{
    internal static async Task<BestHls?> ReadAsync(string url, HttpClient http, Func<string,bool> allowed, CancellationToken token)
    {
        if (!allowed(url)) return null;
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode == 429)
                throw new SourceRateLimitException("DR begrænser HLS-opslag", response.Headers.RetryAfter?.Delta);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 1048576) return null;
            var origin = response.RequestMessage?.RequestUri ?? new Uri(url);
            if (!allowed(origin.AbsoluteUri)) return null;
            await response.Content.LoadIntoBufferAsync(1048576, token).ConfigureAwait(false);
            return Parse(origin, await response.Content.ReadAsStringAsync(token).ConfigureAwait(false), allowed);
        }
        catch (Exception ex) when (ex is not SourceRateLimitException && !token.IsCancellationRequested) { return null; }
    }

    internal static BestHls? Parse(Uri origin, string body, Func<string,bool> allowed)
    {
        var lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0 || lines[0].TrimStart('\uFEFF') != "#EXTM3U") return null;
        string Absolute(string value)
        {
            if (!Uri.TryCreate(origin, value, out var u) || u.Scheme != "https" || !allowed(u.AbsoluteUri))
                throw new FormatException("Ugyldig HLS-adresse");
            return u.AbsoluteUri;
        }
        static string Attr(string line, string key) =>
            Regex.Match(line, "(?:[:,])" + key + "=(?:\"([^\"]*)\"|([^,]*))").Groups.Cast<Group>()
                .Skip(1).FirstOrDefault(g => g.Success)?.Value ?? "";
        var variants = new List<(int Height, long Rate, string Tag, string Url)>();
        for (int i = 0; i + 1 < lines.Length; i++)
        {
            var tag = lines[i];
            if (!tag.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal) || lines[i+1].StartsWith('#')) continue;
            if (!int.TryParse(Attr(tag, "RESOLUTION").Split('x').Last(), out var height) ||
                !long.TryParse(Attr(tag, "BANDWIDTH"), out var rate) || height <= 0 || rate <= 0) continue;
            variants.Add((height, rate, tag, Absolute(lines[i+1])));
        }
        if (variants.Count == 0) return null;
        var best = variants.OrderByDescending(x => x.Height).ThenByDescending(x => x.Rate).First();
        var output = new List<string> { "#EXTM3U" };
        foreach (var line in lines)
        {
            if (line.StartsWith("#EXT-X-VERSION:") || line == "#EXT-X-INDEPENDENT-SEGMENTS") output.Add(line);
            if (!line.StartsWith("#EXT-X-MEDIA:")) continue;
            var type = Attr(line, "TYPE");
            if (type is not ("AUDIO" or "SUBTITLES" or "VIDEO" or "CLOSED-CAPTIONS")) continue;
            if (Attr(best.Tag, type) != Attr(line, "GROUP-ID")) continue;
            output.Add(Regex.Replace(line, "URI=\"([^\"]+)\"", m => "URI=\"" + Absolute(m.Groups[1].Value) + "\""));
        }
        output.Add(best.Tag);
        output.Add(best.Url);
        return new BestHls(string.Join("\n", output) + "\n", best.Height, best.Rate / 1000);
    }
}
