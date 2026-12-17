namespace OpenList.Media.Domain;

public sealed class LibraryProfile
{
    public long LibraryId { get; set; }
    public int Revision { get; set; }
    public string RulesJson { get; set; } = "[]";
    public string? PreferencesJson { get; set; }
    public bool Offline { get; set; }
}

public sealed record LibraryField(string Key, string Label, string Type, string Source,
    string Pattern = "", string Selector = "", bool Searchable = true,
    bool Filterable = true, bool Guest = false, bool Visible = true,
    string Script = "", string Url = "", string Options = "", string Fallbacks = "", string SearchSelector = "",
    bool Sortable = true, string Placement = "detail", string Clean = "", string PluginOptions = "",
    bool Review = false, bool Enabled = true);

public sealed record LibraryPreferences(string Audio = "", string Subtitle = "", string Fit = "contain",
    string Card = "{title}", bool AutoNext = true);

public sealed class LibraryFieldValue
{
    public long ItemId { get; set; }
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public string? Fingerprint { get; set; }
    public long? PersonId { get; set; }
    public double? Numeric { get; set; }
    public bool Locked { get; set; }
    public string Source { get; set; } = "";
    public int Revision { get; set; }
    public bool Searchable { get; set; }
    public bool Filterable { get; set; }
    public bool Guest { get; set; }
    public bool Visible { get; set; }
    public string Label { get; set; } = "";
}

public sealed record MediaSourceInput(string FileName, string Folder, string Title, string Key, string Options = "");

/// <summary>仅用于运维人员在服务器上安装并批准的程序集。</summary>
public interface IMediaSourcePlugin
{
    string Id { get; }
    Task<string?> ExtractAsync(MediaSourceInput input, CancellationToken cancellationToken);
}

public sealed class LibraryExtractionRun
{
    public long Id { get; set; }
    public long LibraryId { get; set; }
    public int Revision { get; set; }
    public string State { get; set; } = "running";
    public int Version { get; set; }
    public bool Incremental { get; set; }
    public long Cursor { get; set; }
    public long LastId { get; set; }
    public int Processed { get; set; }
    public int Errors { get; set; }
    public string? Error { get; set; }
}

public sealed class LibraryFieldChange
{
    public long RunId { get; set; }
    public long ItemId { get; set; }
    public string Key { get; set; } = "";
    public string? Before { get; set; }
    public string After { get; set; } = "";
}
