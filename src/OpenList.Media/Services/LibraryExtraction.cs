using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

internal sealed record ExtractedField(string Key, string? Before, string? After, string? Error);

internal static class LibraryExtraction
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);
    private static readonly User Scanner = User.System("library-extraction");

    internal static LibraryField[] Fields(LibraryProfile profile) =>
        JsonSerializer.Deserialize<LibraryField[]>(profile.RulesJson, Json) ?? [];

    internal static string? Validate(LibraryField[]? fields)
    {
        if (fields is null || fields.Length > 64) return "Expected up to 64 fields";
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in fields)
        {
            if (f is null || !Regex.IsMatch(f.Key ?? "", @"^[a-z][a-z0-9_]{0,47}$") ||
                !keys.Add(f.Key!) || string.IsNullOrWhiteSpace(f.Label) || f.Label.Length > 80)
                return "Invalid or duplicate field key / label";
            if (f.Type is not ("text" or "number" or "date" or "boolean" or "list"))
                return "Invalid field type";
            if (f.Source is not ("filename" or "folder" or "parent" or "path" or "manual" or "json" or "xml" or "nfo" or "txt" or "javascript" or "plugin" or "html" or "probe"))
                return "Invalid field source";
            if (f.Script is null || f.Script.Length > 16384 || f.Url is null || f.Url.Length > 2048 || f.Selector is null || f.Pattern is null || f.Selector.Length > 128 || f.Pattern.Length > 512)
                return "Invalid selector / pattern";
            try { _ = new Regex(f.Pattern, RegexOptions.CultureInvariant, Timeout); }
            catch (ArgumentException) { return "Invalid regular expression: " + f.Key; }
        }
        return null;
    }

    internal static string Normalize(string value, string type)
    {
        value = value.Trim();
        if (value.Length > 4096) throw new FormatException();
        return type switch
        {
            "number" => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n)
                ? n.ToString("R", CultureInfo.InvariantCulture) : throw new FormatException(),
            "boolean" => bool.Parse(value).ToString().ToLowerInvariant(),
            "date" => DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "list" => string.Join(", ", value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct()),
            _ => value
        };
    }

    internal static void Configure(LibraryFieldValue row, LibraryField f, int revision)
    {
        row.Label = f.Label;
        row.Searchable = f.Searchable;
        row.Filterable = f.Filterable;
        row.Guest = f.Guest;
        row.Visible = f.Visible;
        row.Revision = revision;
        row.Numeric = f.Type == "number" && double.TryParse(row.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;
    }

    internal static string? Select(string? input, LibraryField field)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        if (field.Source == "json")
        {
            using var document = JsonDocument.Parse(input);
            var node = document.RootElement;
            foreach (var part in field.Selector.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(part, out var child)) return null;
                node = child;
            }
            input = node.ValueKind == JsonValueKind.Array ? string.Join(", ", node.EnumerateArray()) : node.ToString();
        }
        if (field.Source is "xml" or "nfo")
        {
            using var reader = XmlReader.Create(new StringReader(input), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var doc = XDocument.Load(reader);
            input = string.Join(", ", doc.Descendants().Where(x => x.Name.LocalName == field.Selector).Select(x => x.Value));
        }
        if (field.Pattern.Length > 0)
        {
            var match = Regex.Match(input, field.Pattern, RegexOptions.CultureInvariant, Timeout);
            if (!match.Success) return null;
            input = match.Groups[field.Key].Success ? match.Groups[field.Key].Value :
                match.Groups.Count > 1 ? match.Groups[1].Value : match.Value;
        }
        return string.IsNullOrWhiteSpace(input) ? null : Normalize(input, field.Type);
    }

    internal static async Task<List<ExtractedField>> ExtractAsync(OpenListDbContext db, IFileSystemService fs,
        MediaItem item, MediaFile file, LibraryField[] fields, int revision, bool apply, bool offline, CancellationToken ct, OpenList.Infrastructure.Transcode.VideoTranscodeService? video = null)
    {
        var rows = await db.Set<LibraryFieldValue>().Where(v => v.ItemId == item.Id).ToDictionaryAsync(v => v.Key, ct);
        var result = new List<ExtractedField>();
        var path = file.Path;
        var dir = path[..Math.Max(0, path.LastIndexOf('/'))];
        var cache = new Dictionary<string, string?>();
        OpenList.Infrastructure.Transcode.VideoProbe? probe = null;
        if (fields.Any(f => f.Source == "probe") && video is not null)
        {
            try
            {
                probe = (await video.GetStatusAsync(file.Path, ct)).Probe;
                if (apply && probe is not null)
                {
                    file.DurationSeconds = (int)Math.Ceiling(probe.Duration);
                    file.Resolution = $"{probe.Width}x{probe.Height}";
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException) { probe = null; }
        }
        foreach (var f in fields)
        {
            ct.ThrowIfCancellationRequested();
            rows.TryGetValue(f.Key, out var row);
            if (row?.Locked == true || f.Source == "manual")
            {
                result.Add(new(f.Key, row?.Value, row?.Value, null));
                continue;
            }
            try
            {
                string? input = f.Source switch
                {
                    "filename" => Path.GetFileNameWithoutExtension(path),
                    "folder" => Path.GetFileName(dir),
                    "parent" => Path.GetFileName(dir[..Math.Max(0, dir.LastIndexOf('/'))]),
                    "path" => path,
                    _ => null
                };
                if (f.Source == "probe")
                {
                    input = f.Selector switch
                    {
                        "codec" => probe?.Codec,
                        "duration" => probe?.Duration.ToString(CultureInfo.InvariantCulture),
                        "fps" => probe?.Fps.ToString(CultureInfo.InvariantCulture),
                        "width" => probe?.Width.ToString(),
                        "height" => probe?.Height.ToString(),
                        _ => probe is null ? null : $"{probe.Width}x{probe.Height}"
                    };
                }
                else if (f.Source is "javascript" or "html" or "plugin")
                {
                    try
                    {
                        input = await MediaSourceRunner.RunAsync(f,
                            new(Path.GetFileNameWithoutExtension(path), Path.GetFileName(dir), item.Title, f.Key), offline, ct);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        result.Add(new(f.Key, row?.Value, row?.Value, ex.GetType().Name));
                        continue;
                    }
                }
                else if (input is null && !cache.TryGetValue(f.Source, out input))
                {
                    var stem = dir + "/" + Path.GetFileNameWithoutExtension(path);
                    foreach (var sidecar in new[] { stem, dir + "/metadata", dir + "/movie" })
                    {
                        var read = await fs.ReadFileAsync(sidecar + "." + f.Source, 1024 * 1024, Scanner, ct);
                        if (read.Code != 200 || read.Data is null) continue;
                        input = Encoding.UTF8.GetString(read.Data).TrimStart('\uFEFF');
                        break;
                    }
                    cache[f.Source] = input;
                }
                var value = Select(input, f);
                result.Add(new(f.Key, row?.Value, value ?? row?.Value, value is null ? "no-match" : null));
                if (!apply || value is null) continue;
                if (row is null)
                {
                    row = new LibraryFieldValue { ItemId = item.Id, Key = f.Key };
                    db.Add(row);
                }
                row.Value = value;
                row.Source = f.Source;
                Configure(row, f, revision);
            }
            catch (Exception ex) when (ex is XmlException or JsonException or FormatException or RegexMatchTimeoutException or IOException)
            {
                result.Add(new(f.Key, row?.Value, row?.Value, ex.GetType().Name));
            }
        }
        return result;
    }
}
