using System.Text.Json.Serialization;
using RdtClient.Data.Enums;

namespace RdtClient.Data.Models.Internal;

/// <summary>
/// Immutable roots and assigned relative paths for an opt-in local download layout.
/// Stored on the torrent before starting a downloader. Provider paths remain separate.
/// </summary>
public class LocalPathPlan
{
    // Keep the default at 1 so plans written before versioning changes retain their budget.
    // New assignments explicitly select version 2 in LocalPathHelper.
    public Int32 Version { get; set; } = 1;
    public DownloadClient Client { get; set; }
    public String DownloadRoot { get; set; } = "";
    public String MappedRoot { get; set; } = "";
    public String Aria2Root { get; set; } = "";

    public String? Directory { get; set; }

    // Version 2: provider-internal parent paths mapped to stable local parents inside Directory.
    public Dictionary<String, String> DirectoryPaths { get; set; } = [];
    public Dictionary<Guid, LocalPathFile> Files { get; set; } = [];
}

public class LocalPathFile
{
    public String RelativePath { get; set; } = "";

    public String OriginalFileName { get; set; } = "";

    // Frozen with the assignment. Older plans without this field retain their saved destinations.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public String? ProviderPath { get; set; }
}
