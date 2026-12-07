using OpenList.Media.Services;

namespace OpenList.Tests;

/// <summary>
/// 媒体库白/黑名单（正则）行为回归：这组规则直接决定「哪些文件入库、哪些条目会在重扫时被清理」，
/// 一旦语义反了就是用户数据被误删，必须有测试兜住。
/// </summary>
public class MediaLibraryFilterTests
{
    [Test]
    public async Task RelativePath_Strips_Library_Root()
    {
        var relative = MediaLibraryFilter.RelativePath("/media/movies/A/01.mkv", "/media/movies");
        await Assert.That(relative).IsEqualTo("/A/01.mkv");

        var root = MediaLibraryFilter.RelativePath("/media/movies/A/01.mkv", "/");
        await Assert.That(root).IsEqualTo("/media/movies/A/01.mkv");
    }

    [Test]
    public async Task Allowlist_Requires_A_Match_When_Non_Empty()
    {
        var filter = MediaLibraryFilter.Create(@"^/Movies/", null, "/lib");

        await Assert.That(filter.IsIncluded("/lib/Movies/a.mkv")).IsTrue();
        await Assert.That(filter.IsIncluded("/lib/Shows/b.mkv")).IsFalse();
    }

    [Test]
    public async Task Blocklist_Takes_Precedence_Over_Allowlist()
    {
        var filter = MediaLibraryFilter.Create(@"^/Movies/", @"^/Movies/Sample/", "/lib");

        await Assert.That(filter.IsIncluded("/lib/Movies/Feature/a.mkv")).IsTrue();
        await Assert.That(filter.IsIncluded("/lib/Movies/Sample/a.mkv")).IsFalse();
    }

    [Test]
    public async Task Rules_May_Match_Full_Vfs_Path()
    {
        // 用户可以直接粘贴条目文件列表里的完整路径，而不必换算成相对库根的路径。
        var filter = MediaLibraryFilter.Create(@"^/lib/Movies/", null, "/lib");

        await Assert.That(filter.IsIncluded("/lib/Movies/a.mkv")).IsTrue();
        await Assert.That(filter.IsIncluded("/lib/Shows/b.mkv")).IsFalse();
    }

    [Test]
    public async Task Match_Is_Case_Insensitive()
    {
        var filter = MediaLibraryFilter.Create(null, @"\.TRAILER\.MP4$", "/lib");

        await Assert.That(filter.IsIncluded("/lib/x/movie.trailer.mp4")).IsFalse();
    }

    [Test]
    public async Task Empty_Rules_Include_Everything()
    {
        var filter = MediaLibraryFilter.Create(null, null, "/lib");

        await Assert.That(filter.IsIncluded("/lib/anything.mkv")).IsTrue();
    }

    [Test]
    public async Task Invalid_Regex_Is_Rejected()
    {
        var ok = MediaLibraryFilter.TryCreate("(", null, "/lib", out _, out var error);

        await Assert.That(ok).IsFalse();
        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Contains("invalid include regex")).IsTrue();
    }

    [Test]
    public async Task Normalize_Trims_Deduplicates_And_Clears()
    {
        var normalized = MediaLibraryFilter.Normalize("  ^/A/  \r\n\r\n^/A/\n^/B/ ");
        await Assert.That(normalized).IsEqualTo("^/A/\n^/B/");

        var cleared = MediaLibraryFilter.Normalize("   \n  ");
        await Assert.That(cleared).IsNull();
    }
}
