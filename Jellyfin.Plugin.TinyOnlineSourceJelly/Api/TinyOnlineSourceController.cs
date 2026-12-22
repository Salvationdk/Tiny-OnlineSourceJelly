using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Api;

[ApiController]
[Route("TinyOnlineSource")]
public class TinyOnlineSourceController : ControllerBase
{
    private static readonly Regex SafeIdRegex = new Regex(@"^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled);

    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<TinyOnlineSourceController> _logger;

    public TinyOnlineSourceController(ILibraryManager libraryManager, ILogger<TinyOnlineSourceController> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    [HttpGet("Best/{provider}/{itemId}/master.m3u8")]
    [HttpGet("Play/{provider}/{itemId}")]
    [AllowAnonymous]
    public async Task<IActionResult> Play([FromRoute] string provider, [FromRoute] string itemId, CancellationToken cancellationToken)
    {
        if (!SafeIdRegex.IsMatch(provider) || !SafeIdRegex.IsMatch(itemId))
        {
            return BadRequest("Ugyldigt provider- eller item-id.");
        }

        var adapter = SyncService.GetAdapterByKey(provider);
        if (adapter == null)
        {
            return NotFound("Ukendt adapter.");
        }

        if (adapter is StreamImdbAdapter stream)
        {
            var playback = await stream.Playback(itemId,cancellationToken).ConfigureAwait(false);
            if (!playback.Result.Success || !stream.IsAllowedStreamHost(playback.Result.StreamUrl))
                return NotFound(playback.Result.Error);
            if (playback.Best == null) return Redirect(playback.Result.StreamUrl);
            return Content(playback.Best.Playlist, "application/vnd.apple.mpegurl");
        }

        var resolution = await adapter.ResolveStreamAsync(itemId, SyncService.Http, cancellationToken).ConfigureAwait(false);
        if (!resolution.Success)
        {
            if (resolution.IsAuthError)
            {
                return StatusCode(StatusCodes.Status401Unauthorized, resolution.Error);
            }

            return NotFound(string.IsNullOrWhiteSpace(resolution.Error) ? "Stream ikke tilgængelig." : resolution.Error);
        }

        if (!adapter.IsAllowedStreamHost(resolution.StreamUrl))
        {
            return NotFound("Stream-vært ikke på tilladt liste.");
        }

        if (Request.Path.Value?.EndsWith("/master.m3u8", StringComparison.OrdinalIgnoreCase) == true)
        {
            var best = await BestHls.ReadAsync(resolution.StreamUrl, SyncService.Http, adapter.IsAllowedStreamHost, cancellationToken).ConfigureAwait(false);
            if (best != null) return Content(best.Playlist, "application/vnd.apple.mpegurl");
        }
        return Redirect(resolution.StreamUrl);
    }

    [HttpGet("Categories")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> Categories(CancellationToken cancellationToken) =>
        Ok(await DrtvAdapter.GetCategoriesAsync(SyncService.Http, cancellationToken).ConfigureAwait(false));

    [HttpPost("Remove/{sourceId}")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> Remove(string sourceId, [FromQuery] bool cleanup, CancellationToken cancellationToken)
    {
        if (!SafeIdRegex.IsMatch(sourceId)) return BadRequest();
        var result = await SyncService.RemoveAsync(sourceId, cleanup, _libraryManager, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPost("Sync")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> SyncAll(CancellationToken cancellationToken)
    {
        var result = await SyncService.RunSyncAsync(null, _libraryManager, _logger, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpPost("Sync/{sourceId}")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> SyncOne([FromRoute] string sourceId, CancellationToken cancellationToken)
    {
        if (!SafeIdRegex.IsMatch(sourceId))
        {
            return BadRequest("Ugyldigt kilde-id.");
        }

        var result = await SyncService.RunSyncAsync(sourceId, _libraryManager, _logger, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    private static object Compact123(IEnumerable<LatestFilm> movies) =>
        movies.Select(x => new { x.Id,x.Title,x.Series,x.Genres,x.Rating,x.Year,x.Search,x.Detail,x.Latest });

    [HttpGet("LatestMovies")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> LatestMovies(CancellationToken token) =>
        Ok(Compact123(await LatestMoviesIndex.ReadAsync(Plugin.Instance!.MovieIndexPath,token).ConfigureAwait(false)));

    [HttpPost("LatestMovies")]
    [Authorize(Policy = "RequiresElevation")]
    [RequestSizeLimit(32_000_000)]
    public async Task<IActionResult> IndexLatest([FromBody] LatestFilm[] movies,CancellationToken token,[FromQuery] bool replaceLatest = false,[FromQuery] bool batch = false)
    {
        if (movies.Length is 0 or > 20000) return BadRequest("Ugyldigt antal film.");
        var plugin = Plugin.Instance!;
        var index = await LatestMoviesIndex.MergeAsync(plugin.MovieIndexPath,movies,token,replaceLatest,
            plugin.Configuration.OutputDirectory,plugin.Configuration.UpdateNfo,incremental:batch).ConfigureAwait(false);
        if (batch) return Ok(new { Count = index.Length });
        return Ok(Compact123(index));
    }

    [HttpPost("LatestMovies/Streams")]
    [Authorize(Policy = "RequiresElevation")]
    [RequestSizeLimit(120000)]
    public async Task<IActionResult> MovieStreams([FromBody] Dictionary<string,string> links,CancellationToken token,[FromQuery] bool scan = true)
    {
        var plugin = Plugin.Instance!;
        if (links.Count is 0 or > 100 || links.Keys.Any(k => !LatestMoviesIndex.ValidKey(k)) || links.Values.Any(x => x == null || !LatestMoviesIndex.Allowed(x)) ||
            string.IsNullOrWhiteSpace(plugin.Configuration.OutputDirectory)) return BadRequest();
        var rows = await LatestMoviesIndex.Streams(plugin.MovieIndexPath,plugin.Configuration.OutputDirectory,links,false,token).ConfigureAwait(false);
        if (scan && plugin.Configuration.TriggerLibraryScan)
            await _libraryManager.ValidateMediaLibrary(new Progress<double>(),token).ConfigureAwait(false);
        return Ok(rows);
    }

    [HttpGet("FMoviesCatalog")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> FMovies([FromQuery] bool refresh, CancellationToken cancellationToken) =>
        Ok(await FMoviesCatalog.ReadAsync(refresh,cancellationToken).ConfigureAwait(false));

    [HttpGet("HdfCatalog")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> HdfMovies([FromQuery] bool refresh, CancellationToken cancellationToken) =>
        Ok(await HdfCatalog.ReadAsync(refresh,cancellationToken).ConfigureAwait(false));

    [HttpGet("Registered")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Registered([FromQuery] string q)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Length < 2) return BadRequest();
        return Ok(Plugin.Instance!.Configuration.Sources.SelectMany(src =>
            LibraryExporter.RegisteredFiles(src).Where(f => Path.GetFileName(f.Base).Contains(q,StringComparison.OrdinalIgnoreCase))
                .Select(f => new { Source = src.Id, f.Id, Title = Path.GetFileName(f.Base) + " · " + src.Name })).Take(50).ToList());
    }

    [HttpPost("Action/{mode}")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult RunAction([FromRoute] string mode, [FromServices] MediaBrowser.Controller.MediaEncoding.IMediaEncoder media,
        [FromQuery] string? sourceId, [FromQuery] string? id) =>
        Ok(SyncService.StartAction(mode,sourceId,id,media.EncoderPath,_libraryManager));

    [HttpPost("StartSync")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult StartSyncAll() => Ok(SyncService.StartSyncInBackground(null, _libraryManager, _logger));

    [HttpPost("StartSync/{sourceId}")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult StartSyncOne([FromRoute] string sourceId)
    {
        if (!SafeIdRegex.IsMatch(sourceId)) return BadRequest("Ugyldigt kilde-id.");
        return Ok(SyncService.StartSyncInBackground(sourceId, _libraryManager, _logger));
    }

    [HttpGet("Progress")]
    [Authorize(Policy = "RequiresElevation")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Progress() => Ok(SyncService.GetProgress());

    [HttpPost("Drtv/TestLogin")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> TestDrtvLogin(CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return Ok(new DrtvLoginResult(false, "Plugin er ikke initialiseret."));
        }

        var drtv = SyncService.GetAdapterByKey("drtv") as DrtvAdapter;
        if (drtv == null)
        {
            return Ok(new DrtvLoginResult(false, "DR TV-adapter ikke fundet."));
        }

        var res = await drtv.ForceLoginAndSaveAsync(plugin.Configuration, SyncService.Http, cancellationToken).ConfigureAwait(false);
        if (!res.Success)
        {
            _logger.LogWarning("TinyOnlineSourceJelly DR TV login fejlede: {Message}", res.Message);
        }

        return Ok(res);
    }

    [HttpPost("Drtv/Logout")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> ClearDrtvTokens(CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return Ok(new DrtvLoginResult(false, "Plugin er ikke initialiseret."));
        }

        var drtv = SyncService.GetAdapterByKey("drtv") as DrtvAdapter;
        if (drtv == null)
        {
            return Ok(new DrtvLoginResult(false, "DR TV-adapter ikke fundet."));
        }

        await drtv.ClearTokensAndSaveAsync(plugin.Configuration, cancellationToken).ConfigureAwait(false);
        return Ok(new DrtvLoginResult(true, "Gemte DR TV-tokens er ryddet."));
    }

    [HttpGet("Status")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult GetStatus()
    {
        var plugin = Plugin.Instance;
        if (plugin == null)
        {
            return StatusCode(500, "Plugin ikke initialiseret.");
        }

        return Ok(plugin.Configuration.Sources);
    }
}