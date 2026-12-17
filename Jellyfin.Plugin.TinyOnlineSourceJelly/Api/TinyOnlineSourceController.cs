using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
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

        var resolution = await adapter.ResolveStreamAsync(itemId, SyncService.Http, cancellationToken).ConfigureAwait(false);
        if (!resolution.Success || !adapter.IsAllowedStreamHost(resolution.StreamUrl))
        {
            return NotFound(string.IsNullOrWhiteSpace(resolution.Error) ? "Stream ikke tilgængelig." : resolution.Error);
        }

        return Redirect(resolution.StreamUrl);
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