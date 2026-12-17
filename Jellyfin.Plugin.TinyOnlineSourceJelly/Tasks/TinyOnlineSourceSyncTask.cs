using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Tasks;

public class TinyOnlineSourceSyncTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<TinyOnlineSourceSyncTask> _logger;

    public TinyOnlineSourceSyncTask(ILibraryManager libraryManager, ILogger<TinyOnlineSourceSyncTask> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
        SyncService.StartIntervalTimer(libraryManager, logger);
    }

    public string Name => "Synkroniser TinyOnlineSourceJelly";

    public string Key => "TinyOnlineSourceJellySync";

    public string Description => "Opdaterer lovlige videokilder, henter nye titler/undertekster/covers og fjerner ugyldige poster.";

    public string Category => "Library";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        var res = await SyncService.RunSyncAsync(null, _libraryManager, _logger, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("TinyOnlineSourceJelly Scheduled Task: {Message}", res.Message);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        // Brugeren kan selv sætte tidsplan under Dashboard -> Scheduled Tasks
        return Array.Empty<TaskTriggerInfo>();
    }
}