// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Helpers;

namespace OrgZ.Tests;

/// <summary>
/// Whether two paths that differ only in letter case are one file or two. That is a property
/// of the volume, so it is read from the folder: a folder that lists both spellings holds two
/// files. The folder listing is passed in here, which lets a Windows machine pin what a
/// case-sensitive volume does.
/// </summary>
public class CaseTwinsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("orgz-twins-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>A pretend volume: each folder path mapped to the names inside it.</summary>
    private static Func<string, IEnumerable<string>?> Volume(params (string Folder, string[] Names)[] folders)
    {
        var map = folders.ToDictionary(f => Path.GetFullPath(f.Folder), f => f.Names, StringComparer.Ordinal);
        return folder => map.TryGetValue(Path.GetFullPath(folder), out var names) ? names : null;
    }

    private string P(params string[] parts) => Path.Combine([_root, .. parts]);

    [Fact]
    public void A_folder_that_lists_both_spellings_holds_two_files()
    {
        var volume = Volume((_root, ["Foo.mp3", "foo.mp3", "other.mp3"]));

        Assert.Equal(CaseTwins.Verdict.TwoFiles, CaseTwins.Compare(P("Foo.mp3"), P("foo.mp3"), volume));
    }

    [Fact]
    public void A_folder_that_lists_one_spelling_holds_one_file()
    {
        var volume = Volume((_root, ["foo.mp3", "other.mp3"]));

        Assert.Equal(CaseTwins.Verdict.OneFile, CaseTwins.Compare(P("Foo.mp3"), P("foo.mp3"), volume));
    }

    [Fact]
    public void A_folder_renamed_only_in_case_is_one_folder()
    {
        // The rename that started all this: one folder on disk, two spellings in the database.
        var volume = Volume((_root, ["The Colour and the Shape"]));

        var verdict = CaseTwins.Compare(P("The Colour And The Shape", "11 - Everlong.flac"), P("The Colour and the Shape", "11 - Everlong.flac"), volume);

        Assert.Equal(CaseTwins.Verdict.OneFile, verdict);
    }

    [Fact]
    public void Two_folders_that_differ_only_in_case_hold_two_files()
    {
        var volume = Volume((_root, ["Album", "album"]));

        Assert.Equal(CaseTwins.Verdict.TwoFiles, CaseTwins.Compare(P("Album", "a.mp3"), P("album", "a.mp3"), volume));
    }

    [Fact]
    public void A_difference_below_a_single_folder_is_followed_down_under_the_spelling_on_disk()
    {
        var volume = Volume(
            (_root, ["Album"]),
            (P("Album"), ["Track.mp3", "track.mp3"]));

        Assert.Equal(CaseTwins.Verdict.TwoFiles, CaseTwins.Compare(P("album", "Track.mp3"), P("Album", "track.mp3"), volume));
    }

    [Fact]
    public void A_folder_that_cannot_be_read_gives_no_verdict()
    {
        Assert.Equal(CaseTwins.Verdict.Unknown, CaseTwins.Compare(P("Foo.mp3"), P("foo.mp3"), _ => null));
    }

    [Fact]
    public void A_folder_that_holds_neither_spelling_gives_no_verdict()
    {
        var volume = Volume((_root, ["other.mp3"]));

        Assert.Equal(CaseTwins.Verdict.Unknown, CaseTwins.Compare(P("Foo.mp3"), P("foo.mp3"), volume));
    }

    [Fact]
    public void Paths_that_differ_in_more_than_case_are_not_twins()
    {
        var volume = Volume((_root, ["Foo.mp3", "Bar.mp3"]));

        Assert.Equal(CaseTwins.Verdict.Unknown, CaseTwins.Compare(P("Foo.mp3"), P("Bar.mp3"), volume));
        Assert.Equal(CaseTwins.Verdict.Unknown, CaseTwins.Compare(P("a", "Foo.mp3"), P("Foo.mp3"), volume));
    }

    // ── Against the real disk ─────────────────────────────────

    [Fact]
    public void On_this_machine_the_real_folder_gives_the_answer_the_volume_would()
    {
        var upper = P("Foo.mp3");
        var lower = P("foo.mp3");
        File.WriteAllText(upper, "one");

        // Writing the other spelling either makes a second file (case-sensitive volume) or
        // rewrites the first. The folder then lists two names or one, and the verdict follows.
        File.WriteAllText(lower, "two");
        var names = Directory.GetFiles(_root).Length;

        Assert.Equal(names == 1, CaseTwins.AreOneFile(upper, lower));
    }

    [Fact]
    public void An_offline_folder_falls_back_to_the_operating_systems_usual_answer()
    {
        var gone = Path.Combine(_root, "no-such-folder");

        Assert.Equal(!OperatingSystem.IsLinux(), CaseTwins.AreOneFile(Path.Combine(gone, "Foo.mp3"), Path.Combine(gone, "foo.mp3")));
    }
}
