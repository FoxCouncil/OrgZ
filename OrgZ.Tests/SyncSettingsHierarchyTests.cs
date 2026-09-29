// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Views;

namespace OrgZ.Tests;

/// <summary>
/// How a parent tick in Sync Settings reads: on when it covers everything beneath it, off when it
/// covers nothing, and the third state when only some of what is beneath it is chosen.
/// </summary>
public class SyncSettingsHierarchyTests
{
    [Fact]
    public void Covering_everything_beneath_reads_as_on()
    {
        Assert.True(SyncSettingsDialog.ParentState(coversAll: true, anySelectedBeneath: false));
        Assert.True(SyncSettingsDialog.ParentState(coversAll: true, anySelectedBeneath: true));
    }

    [Fact]
    public void Covering_nothing_reads_as_off()
    {
        Assert.False(SyncSettingsDialog.ParentState(coversAll: false, anySelectedBeneath: false));
    }

    [Fact]
    public void Covering_some_of_it_reads_as_the_third_state()
    {
        Assert.Null(SyncSettingsDialog.ParentState(coversAll: false, anySelectedBeneath: true));
    }
}
