using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.TinyOnlineSourceJelly.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    public string ServerBaseUrl { get; set; } = "http://192.168.0.112:8096";

    public string OutputDirectory { get; set; } = string.Empty;

    public bool RemoveInvalidItems { get; set; } = true;

    public bool TriggerLibraryScan { get; set; } = true;

    public List<SourceEntry> Sources { get; set; } = new List<SourceEntry>();
}

public class SourceEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public string Provider { get; set; } = "auto";

    public bool Enabled { get; set; } = true;

    public int MaxItems { get; set; } = 30;

    public int ValidCount { get; set; }

    public int AddedCount { get; set; }

    public int RemovedCount { get; set; }

    public int InvalidCount { get; set; }

    public string LastSyncUtc { get; set; } = string.Empty;

    public string LastError { get; set; } = string.Empty;

    public List<string> InvalidDetails { get; set; } = new List<string>();
}