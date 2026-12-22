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

namespace MediaBrowser.Controller.Library
{
    public interface ILibraryManager
    {
        void QueueLibraryScan();
        Task ValidateMediaLibrary(IProgress<double> progress, CancellationToken token);
    }
}
namespace Microsoft.Extensions.Logging
{
    public interface ILogger { }
    public static class LoggerExtensions
    {
        public static void LogError(this ILogger logger, Exception error, string message, params object?[] args) { }
        public static void LogWarning(this ILogger logger, Exception error, string message, params object?[] args) { }
    }
}
namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Services
{
    public static partial class LibraryExporter
    {
        internal static Task<string> CoverageAsync(Configuration.SourceEntry source,
            MediaBrowser.Controller.Library.ILibraryManager? manager, CancellationToken token, SyncRunControl? control = null) =>
                Task.FromResult("");
    }
}
