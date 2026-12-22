using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public const string PluginGuid = "7c4a9e21-8d3b-4f6a-9c52-1b8e4d7a0f31";

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        // Reclassify the last complete v35 report without touching media files.
        // Changes are persisted on the next ordinary configuration save.
        foreach (var source in Configuration.Sources ?? new List<SourceEntry>())
            source.ReclassifyLegacyDrmReport();
    }


    public override string Name => "TinyOnlineSourceJelly";

    public override Guid Id => Guid.Parse(PluginGuid);

    public override string Description =>
        "Synkroniserer lovlige videokilder (fx DR TV) til .strm, .nfo, cover og undertekster med direkte streaming.";

    public static Plugin? Instance { get; private set; }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}.Configuration.configPage.html",
                    GetType().Namespace),
            },
        };
    }
}