using System.Text.Json;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;

public sealed record LatestFilm(int Id,string Title,string Year,string Rating,bool Detail,bool Latest,bool Search = false);

internal static class LatestMoviesIndex
{
    private static readonly SemaphoreSlim Gate = new(1,1);
    public static async Task<LatestFilm[]> ReadAsync(string path,CancellationToken token)
    {
        if (!File.Exists(path)) return [];
        return JsonSerializer.Deserialize<LatestFilm[]>(await File.ReadAllTextAsync(path,token).ConfigureAwait(false)) ?? [];
    }

    public static async Task<LatestFilm[]> MergeAsync(string path,LatestFilm[] incoming,CancellationToken token,bool replaceLatest = false)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var index = (await ReadAsync(path,token).ConfigureAwait(false)).ToDictionary(x => x.Id);
            if (replaceLatest && incoming.Length > 0 && incoming.All(x => x is { Id: > 0, Latest: true } &&
                !string.IsNullOrWhiteSpace(x.Title) && x.Title.Length <= 240 && x.Year is { Length: <= 4 } && x.Rating is { Length: <= 5 }))
                foreach (var key in index.Keys.ToArray()) index[key] = index[key] with { Latest = false };
            foreach (var item in incoming)
            {
                if (item == null || item.Id < 1 || string.IsNullOrWhiteSpace(item.Title) || item.Title.Length > 240 ||
                    item.Year is not { Length: <= 4 } || item.Rating is not { Length: <= 5 }) continue;
                index.TryGetValue(item.Id,out var prior);
                index[item.Id] = item with {
                    Search = item.Search || prior?.Search == true, Detail = item.Detail || prior?.Detail == true, Latest = item.Latest || prior?.Latest == true,
                    Year = item.Year.Length == 0 ? prior?.Year ?? "" : item.Year,
                    Rating = item.Rating.Length == 0 ? prior?.Rating ?? "" : item.Rating
                };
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
}
