using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Adapters;
using Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Services;

public static partial class LibraryExporter
{
    internal sealed record Registered(string Id, string Base, string? ShowDir, bool Episode);
    internal static IEnumerable<Registered> RegisteredFiles(SourceEntry source)
    {
        if (string.IsNullOrWhiteSpace(Options.OutputDirectory)) yield break;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Options.OutputDirectory));
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var state = LoadState(Path.Combine(root,StateDirName,SanitizeName(source.Id,"source",48)+".json"));
        foreach (var (key, entry) in state)
        {
            if (!key.StartsWith("drtv:",StringComparison.Ordinal) || !Regex.IsMatch(key[5..],@"^[a-zA-Z0-9_-]{1,64}$")) continue;
            var dir = ResolveSafePath(root,prefix,entry.ItemDir,2);
            if (dir == null || string.IsNullOrWhiteSpace(entry.FileBase) || Path.GetFileName(entry.FileBase) != entry.FileBase) continue;
            var file = Path.Combine(dir,entry.FileBase);
            if (!File.Exists(file+".strm")) continue;
            yield return new(key[5..],file,ResolveSafePath(root,prefix,entry.SeriesDir,1),entry.Kind=="Episode");
        }
    }

    private static bool Missing(string path)
    {
        if (!File.Exists(path)) return true;
        var e = XElement.Load(path);
        return new[]{"title","plot","year","genre","mpaa"}.Any(k => string.IsNullOrWhiteSpace(e.Element(k)?.Value));
    }

    internal static async Task<string?> RefreshAsync(Registered file, SourceEntry source, DrtvAdapter adapter, string mode, CancellationToken token)
    {
        var path = file.Base + ".nfo";
        var http = SyncService.Http;
        if (mode == "quality")
        {
            if (string.IsNullOrWhiteSpace(Options.ServerBaseUrl)) throw new IOException("Angiv Jellyfin-serverens URL.");
            var stream = await adapter.ResolveStreamAsync(file.Id,http,token);
            if (!stream.Success) throw new IOException("Stream utilgængelig");
            var best = await BestHls.ReadAsync(stream.StreamUrl,http,adapter.IsAllowedStreamHost,token);
            if (best == null) throw new IOException("Ukendt kvalitet");
            var tmp = file.Base + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(tmp,Options.ServerBaseUrl.TrimEnd('/') + "/TinyOnlineSource/Best/drtv/" + file.Id + "/master.m3u8",Utf8NoBom,token);
                File.Move(tmp,file.Base+".strm",true);
            }
            finally { File.Delete(tmp); }
            return $"{Path.GetFileName(file.Base)} · {best.Height}p · {best.Kbps} kbps";
        }
        var missing = mode == "missing";
        if (missing && !Missing(path) && (file.ShowDir == null || !Missing(Path.Combine(file.ShowDir,"tvshow.nfo")))) return null;
        if (!Options.UpdateNfo && !missing && File.Exists(path)) return null;
        var item = await adapter.ReadRegisteredAsync(file.Id,file.Episode,http,token) ?? throw new IOException("Ingen metadata");
        if (file.Episode != (item.Kind == MediaItemKind.Episode)) throw new IOException("Ændret indholdstype");
        if (!file.Episode) WriteMovieNfo(path,source.Name,item,missing);
        else
        {
            var season = Regex.Match(Path.GetFileName(Path.GetDirectoryName(file.Base)) ?? "",@"Season (\d+)");
            WriteEpisodeNfo(path,source.Name,item,season.Success ? int.Parse(season.Groups[1].Value) : item.SeasonNumber ?? 1,
                string.IsNullOrWhiteSpace(item.EpisodeTitle) ? item.Title : item.EpisodeTitle,missing);
            if (file.ShowDir != null) WriteTvShowNfo(Path.Combine(file.ShowDir,"tvshow.nfo"),source.Name,item,missing);
        }
        return item.Title;
    }

    private static async Task<bool> ImportMissingAsync(ILibraryManager manager,string path,bool folder,XElement xml,CancellationToken token)
    {
        if (string.Equals(xml.Element("lockdata")?.Value,"true",StringComparison.OrdinalIgnoreCase)) return false;
        var entry = manager.FindByPath(path,folder);
        if (entry == null || entry.IsLocked || !string.Equals(entry.Path,path,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return false;
        bool Editable(MediaBrowser.Model.Entities.MetadataField field) => entry.LockedFields?.Contains(field) != true;
        var changed = false;
        var plot = xml.Element("plot")?.Value.Trim();
        var rating = xml.Element("mpaa")?.Value.Trim();
        var genres = xml.Elements("genre").Select(e => e.Value.Trim()).Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!string.IsNullOrWhiteSpace(plot) && string.IsNullOrWhiteSpace(entry.Overview) && Editable(MediaBrowser.Model.Entities.MetadataField.Overview))
        {
            entry.Overview = plot;
            changed = true;
        }
        if (Options.ExtendedMetadata && !string.IsNullOrWhiteSpace(rating) && string.IsNullOrWhiteSpace(entry.OfficialRating) && Editable(MediaBrowser.Model.Entities.MetadataField.OfficialRating))
        {
            entry.OfficialRating = rating;
            changed = true;
        }
        if (Options.ExtendedMetadata && genres.Length > 0 && (entry.Genres == null || entry.Genres.Length == 0) && Editable(MediaBrowser.Model.Entities.MetadataField.Genres))
        {
            entry.Genres = genres;
            changed = true;
        }
        if (changed) await entry.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport,token).ConfigureAwait(false);
        return changed;
    }

    internal static async Task<string> CoverageAsync(SourceEntry source, ILibraryManager? manager, CancellationToken token, SyncRunControl? control = null)
    {
        int total = 0, year = 0, genre = 0, plot = 0, people = 0, covers = 0, age = 0, updated = 0, errors = 0;
        var shows = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in RegisteredFiles(source))
        {
            using var unit = await SyncRunControl.EnterAsync(control, token).ConfigureAwait(false);
            total++;
            if (File.Exists(f.Episode ? f.Base+"-thumb.jpg" : Path.Combine(Path.GetDirectoryName(f.Base)!,"poster.jpg"))) covers++;
            try
            {
                var xml = XElement.Load(f.Base+".nfo");
                bool Has(string k) => !string.IsNullOrWhiteSpace(xml.Element(k)?.Value);
                if (Has("year")) year++;
                if (Has("genre")) genre++;
                if (Has("plot")) plot++;
                if (Has("actor")) people++;
                if (Has("mpaa")) age++;
                if (manager != null)
                {
                    if (await ImportMissingAsync(manager,f.Base+".strm",false,xml,token).ConfigureAwait(false)) updated++;
                    if (f.ShowDir != null && shows.Add(f.ShowDir) && File.Exists(Path.Combine(f.ShowDir,"tvshow.nfo")))
                    {
                        var show = XElement.Load(Path.Combine(f.ShowDir,"tvshow.nfo"));
                        if (await ImportMissingAsync(manager,f.ShowDir,true,show,token).ConfigureAwait(false)) updated++;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { errors++; }
        }
        return $"{total} titler · Årstal {year} · Genre {genre} · Beskrivelse {plot} · Aldersgrænse {age} · Medvirkende {people} · Billede {covers}" +
            (manager == null ? "" : $" · Udfyldt i Jellyfin {updated}") + (errors == 0 ? "" : $" · Læse-/skrivefejl {errors}");
    }

    internal static async Task<string> DownloadAsync(Registered file, DrtvAdapter adapter, string encoder, Action<string> progress, CancellationToken token)
    {
        var http = SyncService.Http;
        var stream = await adapter.ResolveStreamAsync(file.Id,http,token);
        if (!stream.Success) throw new IOException("Stream utilgængelig");
        var best = await BestHls.ReadAsync(stream.StreamUrl,http,adapter.IsAllowedStreamHost,token)
            ?? throw new IOException("Ingen egnet HLS-variant.");
        var lines = best.Playlist.Split('\n',StringSplitOptions.RemoveEmptyEntries);
        var video = lines.Last();
        var audio = lines.Where(x => x.StartsWith("#EXT-X-MEDIA:") && x.Contains("TYPE=AUDIO"))
            .OrderByDescending(x => x.Contains("DEFAULT=YES")).Select(x => Regex.Match(x,"URI=\"([^\"]+)\"").Groups[1].Value)
            .FirstOrDefault(x => x.Length > 0);
        async Task<double> Check(string url)
        {
            if (!adapter.IsAllowedStreamHost(url)) throw new IOException("Ukendt vært");
            var body = await http.GetStringAsync(url,token);
            if (!body.Contains("#EXT-X-ENDLIST") || body.Contains("#EXT-X-KEY:") || body.Contains("#EXT-X-SESSION-KEY:"))
                throw new IOException("Kun ukrypteret video med fast varighed kan gemmes.");
            return Regex.Matches(body,@"#EXTINF:([0-9.]+)").Sum(m => double.Parse(m.Groups[1].Value,CultureInfo.InvariantCulture));
        }
        var duration = await Check(video);
        if (duration <= 0) throw new IOException("Ukendt varighed");
        if (audio != null) await Check(audio);
        var folder = Path.Combine(Options.OutputDirectory,"Gemte videoer",file.Episode ? "Serier" : "Film");
        if (file.Episode && file.ShowDir != null) folder = Path.Combine(folder,Path.GetFileName(file.ShowDir),Path.GetFileName(Path.GetDirectoryName(file.Base))!);
        else folder = Path.Combine(folder,SanitizeName(Path.GetFileName(file.Base),"video",80)+" ["+file.Id+"]");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Options.OutputDirectory));
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        folder = ResolveSafePath(root, prefix, ToRelativeUnixPath(root, folder), 3)
            ?? throw new IOException("Ugyldig sti til gemte videoer.");
        Directory.CreateDirectory(folder);
        var dest = Path.Combine(folder,Path.GetFileName(file.Base));
        if (File.Exists(dest+".mkv")) throw new IOException("Videoen er allerede gemt.");
        var temp = Path.Combine(folder,Guid.NewGuid().ToString("N")+".partial");
        var start = new ProcessStartInfo(encoder) { UseShellExecute=false, RedirectStandardOutput=true, RedirectStandardError=true, CreateNoWindow=true };
        void Args(params string[] args) { foreach (var arg in args) start.ArgumentList.Add(arg); }
        Args("-nostdin","-hide_banner","-loglevel","error","-xerror","-progress","pipe:1");
        foreach (var input in audio == null ? new[]{video} : new[]{video,audio})
            Args("-protocol_whitelist","https,tls,tcp","-rw_timeout","30000000","-i",input);
        Args("-map","0:v:0","-map",audio == null ? "0:a:0" : "1:a:0","-c","copy","-f","matroska","-n",temp);
        try
        {
            using var proc = Process.Start(start) ?? throw new IOException("FFmpeg kunne ikke starte");
            using var stop = token.Register(() => { try { proc.Kill(true); } catch { } });
            var drain = proc.StandardError.BaseStream.CopyToAsync(Stream.Null);
            double seconds = 0;
            while (await proc.StandardOutput.ReadLineAsync() is string line)
                if (line.StartsWith("out_time_us=") && long.TryParse(line[12..],out var us))
                {
                    seconds = Math.Max(seconds,us / 1000000d);
                    progress($"{best.Height}p · {best.Kbps} kbps · {Math.Min(99,(int)(100*seconds/duration))}%");
                }
            await proc.WaitForExitAsync();
            await drain;
            token.ThrowIfCancellationRequested();
            if (proc.ExitCode != 0 || seconds <= 0 || seconds < duration - Math.Min(2, Math.Max(0.25, duration * 0.01)) || new FileInfo(temp).Length == 0)
                throw new IOException("FFmpeg kunne ikke gemme hele videoen.");
            File.Move(temp,dest+".mkv");
            var warnings = 0;
            void CopyOptional(string from, string to)
            {
                try
                {
                    if (File.Exists(from) && !File.Exists(to) && !File.GetAttributes(from).HasFlag(FileAttributes.ReparsePoint))
                        File.Copy(from,to);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warnings++; }
            }
            foreach (var ext in new[]{".nfo",".da.vtt","-thumb.jpg"}) CopyOptional(file.Base+ext,dest+ext);
            if (!File.Exists(dest+".da.vtt") && !string.IsNullOrEmpty(stream.SubtitleUrl) && adapter.IsAllowedStreamHost(stream.SubtitleUrl))
            {
                await TryDownloadAsync(stream.SubtitleUrl,temp,http,true,token,null,"undertekster");
                if (File.Exists(temp)) File.Move(temp,dest+".da.vtt",false);
                else warnings++;
            }
            var original = Path.GetDirectoryName(file.Base)!;
            var target = folder;
            if (file.Episode && file.ShowDir != null)
            {
                CopyOptional(Path.Combine(original,"season.nfo"),Path.Combine(folder,"season.nfo"));
                original = file.ShowDir;
                target = Path.GetDirectoryName(folder)!;
                CopyOptional(Path.Combine(original,"tvshow.nfo"),Path.Combine(target,"tvshow.nfo"));
            }
            foreach (var name in new[]{"poster.jpg","fanart.jpg","logo.png"})
                CopyOptional(Path.Combine(original,name),Path.Combine(target,name));
            return dest+".mkv" + (warnings > 0 ? " · Nogle ekstra filer kunne ikke kopieres." : "");
        }
        finally { File.Delete(temp); }
    }
}

public static partial class SyncService
{
    internal static SyncResultDto StartAction(string mode, string? sourceId, string? id, string encoder, ILibraryManager manager)
    {
        if (mode is not ("metadata" or "missing" or "quality" or "new" or "download"))
            return new() { Message = "Ukendt handling" };
        SyncRunControl? control;
        lock (RunLock)
        {
            if (scheduledRetry?.Paused == true) return new() { Message = "Genoptag eller stop den pausede synkronisering først." };
            control = ReserveLocked(supportsPause: mode != "download", clearRetry: false);
        }
        if (control == null) return new() { Message = "Vent til den aktive opgave er færdig." };
        _ = Task.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromHours(12));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, control.Token);
            var token = linked.Token;
            var count = 0;
            var errors = 0;
            var warnings = false;
            var completed = "";
            try
            {
                var plugin = Plugin.Instance!;
                var cfg = plugin.Configuration;
                var adapter = new DrtvAdapter();
                var download = mode == "download";
                var sources = cfg.Sources.Where(x => x.IsSupported() && (download ? sourceId == x.Id : x.Enabled)).ToList();
                if (sources.Count == 0) throw new InvalidOperationException("Ingen aktiv kilde.");
                foreach (var src in sources)
                {
                    List<LibraryExporter.Registered> items;
                    using (await control.EnterAsync(token).ConfigureAwait(false))
                        items = LibraryExporter.RegisteredFiles(src).Where(x => !download || x.Id == id).ToList();
                    if (download && items.Count != 1) throw new InvalidOperationException("Titlen findes ikke længere.");
                    UpdateProgress(p =>
                    {
                        p.Phase = mode switch { "quality" => "Opdaterer streams", "new" => "Søger efter nye titler", "download" => "Gemmer video", _ => "Opdaterer metadata" };
                        p.CurrentSourceName = src.Name;
                        p.TotalSources = sources.Count;
                        p.CurrentSourceIndex = sources.IndexOf(src)+1;
                        p.CatalogFound = items.Count;
                        p.CatalogProcessed = 0;
                        p.CatalogTotalKnown = !download && mode != "new";
                    });
                    if (mode == "new")
                    {
                        var batch = await adapter.ScrapeItemsAsync(src,SharedHttp,u => UpdateProgress(p =>
                        {
                            p.CatalogFound = u.CatalogFound;
                            p.CurrentItemTitle = u.CurrentTitle;
                            p.Message = u.Phase;
                            p.HasCatalogCounts = true;
                            p.CatalogProcessed = u.CatalogProcessed;
                            p.CatalogValid = u.CatalogValid;
                            p.CatalogDrm = u.CatalogDrm;
                            p.CatalogMissingLink = u.CatalogMissingLink;
                            p.CatalogUnavailable = u.CatalogUnavailable;
                            p.CatalogFailed = u.CatalogFailed;
                            p.CatalogFiltered = u.CatalogFiltered;
                            p.CatalogUnclassified = u.CatalogUnclassified;
                            p.CatalogTotalKnown = u.CatalogTotalKnown;
                            if (!string.IsNullOrEmpty(u.CatalogWarning)) p.CatalogWarning = u.CatalogWarning;
                        }),token,null,items.Select(f => f.Id), onWorker: (slot, activity) =>
                            {
                                UpdateProgress(p => { if (p.Workers.Length != cfg.EffectiveWorkerCount())
                                    p.Workers = new string[cfg.EffectiveWorkerCount()]; });
                                ReportTitleWorker(slot, activity);
                            }, control: control);
                        errors += batch.CatalogFailed;
                        if (batch.IsPartial || batch.HasUncertainErrors)
                        {
                            warnings = true;
                            UpdateProgress(p => p.CatalogWarning = string.IsNullOrEmpty(batch.CatalogWarning) ? batch.ErrorMessage : batch.CatalogWarning);
                        }
                        if (batch.AbortExport || (batch.HasUncertainErrors && !batch.HasOnlyRetiredListWarnings)) errors++;
                        if (!batch.AbortExport)
                        {
                            var summary = await LibraryExporter.SyncSourceAsync(cfg.OutputDirectory,cfg.ServerBaseUrl,src,batch.ValidItems,
                                cfg.SeparateMoviesAndSeriesFolders,false,true,SharedHttp,token,onWriter: ReportWriter,control: control);
                            count += summary.AddedCount;
                            src.AddedCount = summary.AddedCount;
                            src.ValidCount = items.Count + summary.AddedCount;
                            UpdateProgress(p => p.TotalAdded = count);
                        }
                    }
                    else foreach (var file in items)
                    {
                        using var unit = await control.EnterAsync(token).ConfigureAwait(false);
                        UpdateProgress(p => p.CurrentItemTitle = Path.GetFileName(file.Base));
                        if (download)
                        {
                            completed = "Gemt i " + await LibraryExporter.DownloadAsync(file,adapter,encoder,
                                status => UpdateProgress(p => p.Message = status),token);
                            count++;
                            break;
                        }
                        try
                        {
                            var title = await LibraryExporter.RefreshAsync(file,src,adapter,mode,token);
                            if (title != null)
                            {
                                count++;
                                if (mode == "quality") UpdateProgress(p => p.Quality = title);
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException and not SourceRateLimitException)
                        {
                            errors++;
                            AddRecentError(Path.GetFileName(file.Base) + " · " + ex.GetType().Name);
                        }
                        UpdateProgress(p => { p.CatalogProcessed++; p.TotalValid = count; p.TotalInvalid = errors; p.Message = $"{count} behandlet · {errors} fejl"; });
                    }
                    if (!download && mode != "quality") src.MetadataStatus = await LibraryExporter.CoverageAsync(src, manager, token, control).ConfigureAwait(false);
                }
                using var completedUnit = await control.EnterAsync(token).ConfigureAwait(false);
                if (!download) plugin.SaveConfiguration();
                if (count > 0 && cfg.TriggerLibraryScan) manager.QueueLibraryScan();
            }
            catch (Exception ex)
            {
                errors++;
                completed = ex is IOException or InvalidOperationException or SourceRateLimitException ? ex.Message : "Opgaven blev afbrudt · " + ex.GetType().Name;
            }
            finally
            {
                UpdateProgress(p =>
                {
                    p.IsRunning = false; p.HasCompleted = true; p.Success = errors==0; p.HasWarnings = warnings;
                    p.WriterActivity = ""; p.Workers = Array.Empty<string>();
                    p.Phase = errors != 0 ? "Afsluttet med fejl" : warnings ? "Færdig med bemærkning" : "Færdig";
                    p.Message = completed.Length > 0 ? completed : $"{count} behandlet · {errors} fejl";
                    p.FinishedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
                });
                await ReleaseRunAsync(control).ConfigureAwait(false);
            }
        });
        return new() { Started = true, Success = true, Message = "Opgaven er startet." };
    }
}
