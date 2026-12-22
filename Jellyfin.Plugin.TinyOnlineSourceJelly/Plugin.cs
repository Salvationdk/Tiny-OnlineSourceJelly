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
        MovieIndexPath = System.IO.Path.Combine(applicationPaths.DataPath,"TinyOnlineSourceJelly","123movies.json");
        Instance = this;
    }

    internal string MovieIndexPath { get; }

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