// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.ViewModels;

namespace OrgZ.Tests;

/// <summary>
/// When a volume label change counts as a rename. FAT32 stores labels uppercased and clipped to 11
/// characters, and OrgZ's own rename sets the label too - none of those may echo back as a rename.
/// </summary>
public class DeviceLabelRenameTests
{
    [Theory]
    [InlineData("foxShuffle", "FOXSHUFFLE")]          // FAT32 uppercases
    [InlineData("Debbie's iPod", "DEBBIE'S IP")]      // and clips to 11
    [InlineData("foxPOD", "foxPOD")]
    public void A_label_that_restates_the_name_is_not_a_rename(string name, string label)
    {
        Assert.True(MainWindowViewModel.IsSameNameAsLabel(name, label));
    }

    [Theory]
    [InlineData("foxShuffle", "RUNNING")]
    [InlineData("Debbie's iPod", "DEBBIE")]           // shorter than the clip: a different name
    [InlineData(null, "IPOD")]
    public void A_different_label_is_a_rename(string? name, string label)
    {
        Assert.False(MainWindowViewModel.IsSameNameAsLabel(name, label));
    }
}
