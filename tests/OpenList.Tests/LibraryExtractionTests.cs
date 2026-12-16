using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Tests;

public class LibraryExtractionTests
{
    [Test]
    public async Task CapturesAndTypes()
    {
        var field = new LibraryField("episode", "Episode", "number", "filename", @"S\d+E(?<episode>\d+)");
        await Assert.That(LibraryExtraction.Select("S03E005 - Lecture", field)).IsEqualTo("5");
        await Assert.That(LibraryExtraction.Select("note", field)).IsNull();
        await Assert.That(LibraryExtraction.Validate([field, field])).IsNotNull();
        await Assert.That(LibraryExtraction.Validate([field with { Pattern = "[" }])).IsNotNull();
    }

    [Test]
    public async Task SidecarsAndVisibility()
    {
        var field = new LibraryField("tags", "Tags", "list", "json", Selector: "film.tags");
        await Assert.That(LibraryExtraction.Select("""{"film":{"tags":["One","Two","One"]}}""", field)).IsEqualTo("One, Two");
        await Assert.That(LibraryExtraction.Select("<movie><genre>Drama</genre><genre>Crime</genre></movie>",
            field with { Source = "nfo", Selector = "genre" })).IsEqualTo("Drama, Crime");
        var value = new LibraryFieldValue { Key = field.Key, Value = "One", Locked = true };
        LibraryExtraction.Configure(value, field, 4);
        await Assert.That(value.Guest).IsFalse();
        await Assert.That(value.Locked).IsTrue();
        await Assert.That(value.Revision).IsEqualTo(4);
    }
}
