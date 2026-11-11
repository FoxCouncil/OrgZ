// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Helpers;

namespace OrgZ.Tests;

/// <summary>
/// The Cancel scope of a sync gesture. There was one for the whole app: a sync to a second
/// device took the first device's token, and when the first sync ended it disposed that token
/// under the second, which Cancel could then no longer stop.
/// </summary>
public class DeviceSyncScopesTests
{
    private const string Nano = "E:\\";
    private const string Classic = "F:\\";

    [Fact]
    public void The_first_sync_on_a_device_owns_its_scope_and_a_nested_sync_joins_it()
    {
        var scopes = new DeviceSyncScopes();

        var (planToken, planOwns) = scopes.Begin(Nano);
        var (playlistToken, playlistOwns) = scopes.Begin(Nano);

        Assert.True(planOwns);
        Assert.False(playlistOwns);
        Assert.Equal(planToken, playlistToken);
    }

    [Fact]
    public void A_nested_sync_that_ends_leaves_the_gesture_running()
    {
        var scopes = new DeviceSyncScopes();
        var (token, _) = scopes.Begin(Nano);
        var (_, nestedOwns) = scopes.Begin(Nano);

        scopes.End(Nano, nestedOwns);

        Assert.True(scopes.IsOpen(Nano));
        scopes.CancelAll();
        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public void A_sync_to_a_second_device_gets_its_own_scope()
    {
        var scopes = new DeviceSyncScopes();

        var (nanoToken, nanoOwns) = scopes.Begin(Nano);
        var (classicToken, classicOwns) = scopes.Begin(Classic);

        Assert.True(nanoOwns);
        Assert.True(classicOwns);
        Assert.NotEqual(nanoToken, classicToken);
    }

    [Fact]
    public void The_first_device_finishing_does_not_end_the_second_devices_scope()
    {
        var scopes = new DeviceSyncScopes();
        var (_, nanoOwns) = scopes.Begin(Nano);
        var (classicToken, _) = scopes.Begin(Classic);

        scopes.End(Nano, nanoOwns);

        Assert.False(scopes.IsOpen(Nano));
        Assert.True(scopes.IsOpen(Classic));

        // The token still works, and Cancel still reaches the sync that is left.
        using (classicToken.Register(() => { }))
        {
        }
        scopes.CancelAll();
        Assert.True(classicToken.IsCancellationRequested);
    }

    [Fact]
    public void Cancel_stops_every_device()
    {
        var scopes = new DeviceSyncScopes();
        var (nanoToken, _) = scopes.Begin(Nano);
        var (classicToken, _) = scopes.Begin(Classic);

        scopes.CancelAll();

        Assert.True(nanoToken.IsCancellationRequested);
        Assert.True(classicToken.IsCancellationRequested);
    }

    [Fact]
    public void A_new_gesture_after_a_cancelled_one_starts_clean()
    {
        var scopes = new DeviceSyncScopes();
        var (_, owns) = scopes.Begin(Nano);
        scopes.CancelAll();
        scopes.End(Nano, owns);

        var (token, ownsAgain) = scopes.Begin(Nano);

        Assert.True(ownsAgain);
        Assert.False(token.IsCancellationRequested);
    }

    [Fact]
    public void Cancel_with_no_sync_running_does_nothing()
    {
        new DeviceSyncScopes().CancelAll();
    }
}
