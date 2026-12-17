using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

public class SyncResultDto
{
    public bool Success { get; set; }

    public string Message { get; set; } = string.Empty;

    public int TotalAdded { get; set; }

    public int TotalRemoved { get; set; }

    public int TotalValid { get; set; }
}

public static class SyncService
{
    private static readonly SemaphoreSlim SyncLock = new SemaphoreSlim(1, 1);
    private static readonly HttpClient SharedHttp = new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(25),
    };

    private static readonly IWebKildeAdapter[] Adapters = new IWebKildeAdapter[]
    {
        new DrtvAdapter(),
    };

    public static HttpClient Http => SharedHttp;

    public static IWebKildeAdapter? GetAdapterByKey(string providerKey) =>
        Adapters.FirstOrDefault(a => string.Equals(a.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase));

    public static IWebKildeAdapter? ResolveAdapter(SourceEntry source)
    {
        if (!string.IsNullOrWhiteSpace(source.Provider) &&
            !string.Equals(source.Provider, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return GetAdapterByKey(source.Provider);
        }

        return Adapters.FirstOrDefault(a => a.CanHandle(source.Url));
    }

    public static async Task<SyncResultDto> RunSyncAsync(
        string? onlySourceId,
        ILibraryManager? libraryManager,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return new SyncResultDto { Success = false, Message = "Plugin er ikke initialiseret." };
        }

        if (!await SyncLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new SyncResultDto { Success = false, Message = "En synkronisering kører allerede." };
        }

        try
        {
            var config = plugin.Configuration;
            if (string.IsNullOrWhiteSpace(config.OutputDirectory))
            {
                return new SyncResultDto
                {
                    Success = false,
                    Message = "Angiv først en biblioteksmappe i indstillingerne og tryk Gem.",
                };
            }

            if (!config.UseDirectStreamUrls && string.IsNullOrWhiteSpace(config.ServerBaseUrl))
            {
                return new SyncResultDto
                {
                    Success = false,
                    Message = "Angiv Jellyfin-serverens URL i indstillingerne, eller slå direkte HLS-URL til.",
                };
            }

            var serverBaseUrl = (config.ServerBaseUrl ?? string.Empty).Trim().TrimEnd('/');

            var targets = string.IsNullOrWhiteSpace(onlySourceId)
                ? config.Sources.Where(s => s.Enabled).ToList()
                : config.Sources.Where(s => string.Equals(s.Id, onlySourceId, StringComparison.OrdinalIgnoreCase)).ToList();

            if (targets.Count == 0)
            {
                return new SyncResultDto { Success = true, Message = "Ingen aktive kilder at synkronisere." };
            }

            var result = new SyncResultDto { Success = true };
            var hadAbort = false;

            foreach (var source in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                source.LastSyncUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'");
                source.LastError = string.Empty;
                source.InvalidDetails = new List<string>();

                var adapter = ResolveAdapter(source);
                if (adapter == null)
                {
                    source.LastError = "Ingen kompatibel lovlig adapter fundet for dette link.";
                    hadAbort = true;
                    continue;
                }

                try
                {
                    var scraped = await adapter.ScrapeItemsAsync(source, SharedHttp, cancellationToken).ConfigureAwait(false);
                    if (scraped.AbortExport)
                    {
                        source.LastError = string.IsNullOrWhiteSpace(scraped.ErrorMessage)
                            ? "Synkronisering afbrudt for at beskytte eksisterende bibliotek."
                            : scraped.ErrorMessage;
                        source.InvalidCount = scraped.InvalidDetails.Count;
                        source.InvalidDetails = scraped.InvalidDetails.Take(50).ToList();
                        hadAbort = true;
                        continue;
                    }

                    var exported = await LibraryExporter.SyncSourceAsync(
                        config.OutputDirectory,
                        serverBaseUrl,
                        source,
                        scraped.ValidItems,
                        config.SeparateMoviesAndSeriesFolders,
                        config.RemoveInvalidItems,
                        SharedHttp,
                        cancellationToken).ConfigureAwait(false);

                    source.ValidCount = exported.ValidCount;
                    source.AddedCount = exported.AddedCount;
                    source.RemovedCount = exported.RemovedCount;
                    source.InvalidCount = scraped.InvalidDetails.Count;
                    source.InvalidDetails = scraped.InvalidDetails.Take(50).ToList();

                    result.TotalValid += exported.ValidCount;
                    result.TotalAdded += exported.AddedCount;
                    result.TotalRemoved += exported.RemovedCount;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    source.LastError = ex.Message;
                    hadAbort = true;
                    logger?.LogError(ex, "TinyOnlineSourceJelly fejl ved synkronisering af {SourceName}", source.Name);
                }
            }

            plugin.SaveConfiguration();

            if (config.TriggerLibraryScan && libraryManager != null && (result.TotalAdded > 0 || result.TotalRemoved > 0))
            {
                try
                {
                    await libraryManager.ValidateMediaLibrary(new Progress<double>(), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning(ex, "Kunne ikke starte automatisk Jellyfin biblioteksscan.");
                }
            }

            result.Success = !hadAbort;
            result.Message = hadAbort
                ? $"Delvis fejl/login påkrævet (eksisterende bibliotek bevaret). {result.TotalValid} gyldige, {result.TotalAdded} nye, {result.TotalRemoved} fjernet."
                : $"Synkronisering færdig: {result.TotalValid} gyldige, {result.TotalAdded} nye, {result.TotalRemoved} fjernet.";
            return result;
        }
        finally
        {
            SyncLock.Release();
        }
    }
}