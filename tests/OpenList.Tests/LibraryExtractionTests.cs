using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Tests;

public class LibraryExtractionTests
{
    [Test]
    public async Task LegacyRulesAndBoundedHistory()
    {
        var profile = new LibraryProfile { Revision = 1, Offline = true,
            RulesJson = """[{"key":"tag","label":"Tag","source":"folder","type":"text"}]""" };
        var field = LibraryExtraction.Fields(profile).Single();
        await Assert.That(LibraryExtraction.Validate([field])).IsNull();
        for (var n = 2; n <= 12; n++)
        {
            profile.RulesJson = LibraryExtraction.SaveRevision(profile, [field with { Label = n.ToString() }], true);
            profile.Revision++;
        }
        await Assert.That(LibraryExtraction.Fields(profile).Single().Label).IsEqualTo("12");
        await Assert.That(LibraryExtraction.History(profile).Last().Version).IsEqualTo(3);
    }

    [Test]
    public async Task ChoiceRulesAndFallbacks()
    {
        var field = new LibraryField("tag", "Tag", "multi", "filename", Options: "A,B", Fallbacks: "folder,parent");
        await Assert.That(LibraryExtraction.Validate([field])).IsNull();
        await Assert.That(LibraryExtraction.Validate([field with { Fallbacks = "filename" }])).IsNotNull();
        await Assert.That(LibraryExtraction.Normalize("A,B,A", field)).IsEqualTo("A, B");
        await Assert.That(() => LibraryExtraction.Normalize("C", field)).Throws<FormatException>();
        await Assert.That(() => LibraryExtraction.Normalize("file:///local", "image")).Throws<FormatException>();
    }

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
