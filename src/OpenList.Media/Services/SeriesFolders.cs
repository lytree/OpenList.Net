using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

internal sealed partial class SeriesFolders(string root, string? json)
{
    public HashSet<string> Paths { get; } = json is null ? [] : JsonSerializer.Deserialize<HashSet<string>>(json)!;

    // 仅接管直属视频和一层明确的季目录，避免吞掉相邻剧目、花絮等普通子目录。
    public string Resolve(string path)
    {
        if (Paths.Count > 0)
        {
            var parent = DirectoryOf(path);
            if (Paths.Contains(parent)) return parent;
            if (SeasonDirectory().IsMatch(Path.GetFileName(parent)) && Paths.Contains(DirectoryOf(parent)))
                return DirectoryOf(parent);
        }
        return MediaNaming.ResolveItemDirectory(path, root);
    }

    private static string DirectoryOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash > 0 ? path[..slash] : "/";
    }

    public MediaItem NewItem(long libraryId, MediaLibraryType libraryType, string dir, DateTimeOffset now)
    {
        var (title, year) = MediaNaming.ParseTitle(dir, root);
        var item = new MediaItem
        {
            LibraryId = libraryId, Type = MediaNaming.ResolveItemType(libraryType, root, dir),
            Title = title, Year = year, Code = MediaNaming.ExtractCode(dir),
            Status = MediaItemStatus.Pending, Provenance = MediaProvenance.Automatic,
            DirectoryPath = dir, CreatedAt = now, UpdatedAt = now,
        };
        ApplyType(item);
        return item;
    }

    public void ApplyType(MediaItem item)
    {
        var work = DirectoryWork.Require(item);
        if (Paths.Contains(work.Path))
        {
            item.TypeBeforeGrouping ??= item.Type;
            item.Type = MediaLibraryType.TvShow;
        }
        else if (item.TypeBeforeGrouping is { } original)
        {
            item.Type = original;
            item.TypeBeforeGrouping = null;
        }
    }

    [GeneratedRegex(@"^(?:(?:season|s)[ ._-]*(?<s>[0-9]{1,3})|第\s*(?<s>[0-9一二三四五六七八九十两]{1,3})\s*季)$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonDirectory();

    [GeneratedRegex(@"(?:s(?<s>[0-9]{1,3})[ ._-]*ep?|(?<![0-9])(?<s>[0-9]{1,2})x|(?<![a-z])ep?)[ ._-]*(?<e>[0-9]{1,4})(?![0-9])|(?:第\s*(?<s>[0-9一二三四五六七八九十两]{1,3})\s*季.*?)?第\s*(?<e>[0-9]{1,4})\s*[集话話]|^(?<e>[0-9]{1,4})$", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeName();

    public static void Identify(MediaFile file, string dir)
    {
        var match = EpisodeName().Match(Path.GetFileNameWithoutExtension(file.Path));
        var season = match.Groups["s"].Value;
        var parent = DirectoryOf(file.Path);
        if (season.Length == 0 && parent != dir)
            season = SeasonDirectory().Match(Path.GetFileName(parent)).Groups["s"].Value;
        file.Season = season.Length > 0 ? ParseChineseNumber(season) : 1;
        file.Episode = int.TryParse(match.Groups["e"].Value, out var episode) && episode > 0 ? episode : null;
    }

    internal static int ParseChineseNumber(string value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var digits)) return digits;
        static int Digit(char ch, int fallback) => ch == '两' ? 2 :
            "零一二三四五六七八九".IndexOf(ch) is > 0 and var n ? n : fallback;
        if (value.Length == 0) return 1;
        var ten = value.IndexOf('十');
        if (ten < 0) return Digit(value[0], 1);
        var tens = ten == 0 ? 1 : Digit(value[0], 1);
        var ones = ten == value.Length - 1 ? 0 : Digit(value[ten + 1], 0);
        return tens * 10 + ones;
    }

    private static readonly StringComparer Natural = StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.NumericOrdering);

    public static List<MediaFile> Ordered(IEnumerable<MediaFile> files) =>
        files.OrderBy(f => f.Season).ThenBy(f => f.Episode ?? int.MaxValue)
            .ThenBy(f => f.Path, Natural).ThenBy(f => f.Path, StringComparer.Ordinal).ToList();
}
