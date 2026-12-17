// Isolate the source adapter and exporter from the live Jellyfin host.
namespace MediaBrowser.Model.Plugins
{
    public class BasePluginConfiguration { }
}
namespace Jellyfin.Plugin.TinyOnlineSourceJelly
{
    public class Plugin
    {
        public static Plugin Instance { get; } = new();
        public Configuration.PluginConfiguration Configuration { get; } = new();
        public void SaveConfiguration() { }
    }
}
