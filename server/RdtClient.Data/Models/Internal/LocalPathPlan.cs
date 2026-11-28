using RdtClient.Data.Enums;

namespace RdtClient.Data.Models.Internal;

/// <summary>
/// Immutable roots and assigned relative paths for an opt-in local download layout.
/// Stored on the torrent before starting a downloader. Provider paths remain separate.
/// </summary>
public class LocalPathPlan
{
    public Int32 Version { get; set; } = 1;
    public DownloadClient Client { get; set; }
    public String DownloadRoot { get; set; } = "";
    public String MappedRoot { get; set; } = "";
    public String Aria2Root { get; set; } = "";
    public String? Directory { get; set; }
    public Dictionary<Guid, LocalPathFile> Files { get; set; } = [];
}

public class LocalPathFile
{
    public String RelativePath { get; set; } = "";
    public String OriginalFileName { get; set; } = "";
}
