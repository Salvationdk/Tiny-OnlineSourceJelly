using Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

internal static class AtomicWriteTests
{
    internal static async Task RunAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tlj-atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "title.strm");
            await File.WriteAllTextAsync(path, "previous-valid-link");
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try
            {
                await LibraryExporter.WriteAtomicTextAsync(path, "cancelled-link", cancel.Token);
                throw new Exception("Cancelled write finished unexpectedly");
            }
            catch (OperationCanceledException) { }
            if (await File.ReadAllTextAsync(path) != "previous-valid-link" || Directory.GetFiles(dir).Length != 1)
                throw new Exception("Cancelled write destroyed existing link or left temporary files");
            await LibraryExporter.WriteAtomicTextAsync(path, "new-valid-link", CancellationToken.None);
            if (await File.ReadAllTextAsync(path) != "new-valid-link" || Directory.GetFiles(dir).Length != 1)
                throw new Exception("Atomic link replacement failed");
        }
        finally { Directory.Delete(dir, true); }
    }
}
