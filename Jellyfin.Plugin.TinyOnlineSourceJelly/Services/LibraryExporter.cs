using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

public class ExportSummary
{
    public int ValidCount { get; set; }

    public int AddedCount { get; set; }

    public int RemovedCount { get; set; }
}

public static class LibraryExporter
{
    private const string StateFileName = ".tinyonlinesource-state.json";
    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

    public static async Task<ExportSummary> SyncSourceAsync(
        string outputRoot,
        string serverBaseUrl,
        SourceEntry source,
        List<MediaItemInfo> validItems,
        bool removeInvalid,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        var summary = new ExportSummary { ValidCount = validItems.Count };
        var sourceDir = Path.GetFullPath(Path.Combine(outputRoot, SanitizeName(source.Name, "Kilde")));
        var rootFull = Path.GetFullPath(outputRoot);
        if (!sourceDir.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Ugyldig kildemappe uden for output-mappen.");
        }

        Directory.CreateDirectory(sourceDir);

        var statePath = Path.Combine(sourceDir, StateFileName);
        var previous = LoadState(statePath);
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        var cleanBaseUrl = serverBaseUrl.TrimEnd('/');

        foreach (var item in validItems)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var key = $"{item.Provider}:{item.ItemId}";
            var folderName = SanitizeName(
                item.Year.HasValue ? $"{item.Title} ({item.Year.Value}) [{item.ItemId}]" : $"{item.Title} [{item.ItemId}]",
                item.ItemId);
            var itemDir = Path.Combine(sourceDir, folderName);
            Directory.CreateDirectory(itemDir);

            var baseName = SanitizeName(item.Title, item.ItemId);
            var streamTarget = item.UseRedirectEndpoint
                ? $"{cleanBaseUrl}/TinyOnlineSource/Play/{Uri.EscapeDataString(item.Provider)}/{Uri.EscapeDataString(item.ItemId)}"
                : item.DirectStreamUrl;

            await File.WriteAllTextAsync(Path.Combine(itemDir, $"{baseName}.strm"), streamTarget, Utf8NoBom, cancellationToken).ConfigureAwait(false);
            WriteNfo(Path.Combine(itemDir, $"{baseName}.nfo"), source.Name, item);

            if (!string.IsNullOrWhiteSpace(item.CoverUrl))
            {
                await TryDownloadAsync(item.CoverUrl, Path.Combine(itemDir, "poster.jpg"), http, expectWebVtt: false, cancellationToken).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(item.SubtitleUrl))
            {
                var lang = string.IsNullOrWhiteSpace(item.SubtitleLanguage) ? "da" : item.SubtitleLanguage;
                await TryDownloadAsync(item.SubtitleUrl, Path.Combine(itemDir, $"{baseName}.{lang}.vtt"), http, expectWebVtt: true, cancellationToken).ConfigureAwait(false);
            }

            if (!previous.ContainsKey(key))
            {
                summary.AddedCount++;
            }

            current[key] = folderName;
        }

        if (removeInvalid)
        {
            foreach (var old in previous)
            {
                if (current.ContainsKey(old.Key))
                {
                    continue;
                }

                var oldDir = Path.GetFullPath(Path.Combine(sourceDir, old.Value));
                if (oldDir.StartsWith(sourceDir, StringComparison.OrdinalIgnoreCase) && Directory.Exists(oldDir))
                {
                    Directory.Delete(oldDir, recursive: true);
                    summary.RemovedCount++;
                }
            }
        }
        else
        {
            foreach (var old in previous)
            {
                if (!current.ContainsKey(old.Key))
                {
                    current[old.Key] = old.Value;
                }
            }
        }

        var stateJson = JsonSerializer.Serialize(current, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(statePath, stateJson, Utf8NoBom, cancellationToken).ConfigureAwait(false);
        return summary;
    }

    private static void WriteNfo(string nfoPath, string sourceName, MediaItemInfo item)
    {
        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(
                "movie",
                new XElement("title", item.Title),
                new XElement("plot", item.Description),
                item.Year.HasValue ? new XElement("year", item.Year.Value) : null,
                new XElement("studio", sourceName),
                new XElement(
                    "uniqueid",
                    new XAttribute("type", "tinyonlinesource"),
                    new XAttribute("default", "true"),
                    $"{item.Provider}:{item.ItemId}")));

        using var stream = File.Create(nfoPath);
        doc.Save(stream);
    }

    private static async Task TryDownloadAsync(string url, string destinationPath, HttpClient http, bool expectWebVtt, CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return;
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > 15_000_000)
            {
                return;
            }

            if (expectWebVtt)
            {
                var head = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 32)).TrimStart('\uFEFF', ' ', '\r', '\n');
                if (!head.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            await File.WriteAllBytesAsync(destinationPath, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Cover/undertekster er valgfri berigelse; fejler ikke hele stream-eksporten
        }
    }

    private static Dictionary<string, string> LoadState(string statePath)
    {
        if (!File.Exists(statePath))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        try
        {
            var raw = File.ReadAllText(statePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(raw)
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    public static string SanitizeName(string raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : (cleaned.Length > 100 ? cleaned.Substring(0, 100).TrimEnd() : cleaned);
    }
}