using System.Net;
using System.Text;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

internal static class WriterTelemetryTests
{
    internal static async Task RunAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "tiny-writer-tests-" + Guid.NewGuid());
        using var http = new HttpClient(new Fixtures());
        var source = new SourceEntry { Name = "DR test" };
        var item = new MediaItemInfo
        {
            Provider = "drtv",
            ItemId = "writer-test",
            Title = "Testfilm",
            Description = "En testbeskrivelse",
            DirectStreamUrl = "https://media.dr.dk/test.m3u8",
            UseRedirectEndpoint = false,
            CoverUrl = "https://media.dr.dk/cover.jpg",
            BackdropUrl = "https://media.dr.dk/fanart.jpg",
            SubtitleUrl = "https://media.dr.dk/sub.vtt",
        };
        var events = new List<string>();
        try
        {
            await LibraryExporter.SyncSourceAsync(path, "", source, [item], true, true, false, http, default, onWriter: events.Add);
            string[] expected =
            [
                "Læser eksisterende eksportregister", "Skriver afspilningslink (.strm)",
                "Skriver filmmetadata (.nfo): titel og beskrivelse", "Henter coverbillede", "Gemmer coverbillede",
                "Henter baggrundsbillede", "Gemmer baggrundsbillede", "Henter undertekster", "Gemmer undertekster",
                "Gemmer eksportregister", "",
            ];
            Check(events.SequenceEqual(expected), "Actual writer phases reported out of order or omitted.");
            Check(Directory.GetFiles(path, "*.vtt", SearchOption.AllDirectories).Length == 1, "Subtitle fixture not written.");

            events.Clear();
            var incoming = System.Threading.Channels.Channel.CreateUnbounded<MediaItemInfo>();
            using var cancel = new CancellationTokenSource();
            var pending = LibraryExporter.SyncSourceAsync(path, "", source, [], true, false, true, http,
                cancel.Token, incoming: incoming.Reader, onWriter: events.Add);
            cancel.Cancel();
            try
            {
                await pending;
                throw new InvalidOperationException("Cancelled wait did not throw.");
            }
            catch (OperationCanceledException) { }
            Check(events.Contains("Venter på titler") && events.LastOrDefault() == "",
                "Writer phase did not clear on cancelled wait.");

            events.Clear();
            await LibraryExporter.SyncSourceAsync(path, "", source, [], true, true, false, http, default, onWriter: events.Add);
            Check(events.Contains("Rydder udløbet eksport op") && events.LastOrDefault() == "",
                "Cleanup not reported or did not clear writer status.");
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private sealed class Fixtures : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(
                    request.RequestUri!.AbsolutePath.EndsWith(".vtt", StringComparison.Ordinal) ? "WEBVTT\n\n" : "Image fixture")),
            });
    }
}
