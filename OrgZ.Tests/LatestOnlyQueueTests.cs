// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Helpers;

namespace OrgZ.Tests;

/// <summary>
/// The queue behind a device's sidebar playlists. A sync of 85 playlists published after every one, each
/// publish rebuilt all 85 rows, and the window froze for half a minute at the end of the sync. A burst of
/// updates must become one, carrying the newest list - and nothing published in the burst may be lost.
/// </summary>
public class LatestOnlyQueueTests
{
    [Fact]
    public void The_first_offer_asks_for_a_dispatch_and_the_rest_do_not()
    {
        var queue = new LatestOnlyQueue<int>();

        Assert.True(queue.Offer("E:\\", 1));
        for (int i = 2; i <= 85; i++)
        {
            Assert.False(queue.Offer("E:\\", i));
        }
    }

    [Fact]
    public void The_dispatch_takes_the_newest_value_once()
    {
        var queue = new LatestOnlyQueue<int>();
        queue.Offer("E:\\", 1);
        queue.Offer("E:\\", 2);
        queue.Offer("E:\\", 3);

        Assert.True(queue.TryTake("E:\\", out var latest));
        Assert.Equal(3, latest);
        Assert.False(queue.TryTake("E:\\", out _));
    }

    [Fact]
    public void After_a_take_the_next_offer_asks_for_a_new_dispatch()
    {
        var queue = new LatestOnlyQueue<int>();
        queue.Offer("E:\\", 1);
        queue.TryTake("E:\\", out _);

        Assert.True(queue.Offer("E:\\", 2));
    }

    [Fact]
    public void Devices_are_queued_separately()
    {
        var queue = new LatestOnlyQueue<string>();

        Assert.True(queue.Offer("E:\\", "foxPOD"));
        Assert.True(queue.Offer("F:\\", "BriPod"));
        Assert.True(queue.TryTake("F:\\", out var f));
        Assert.Equal("BriPod", f);
        Assert.True(queue.TryTake("E:\\", out var e));
        Assert.Equal("foxPOD", e);
    }

    [Fact]
    public void Drive_letters_match_regardless_of_case()
    {
        var queue = new LatestOnlyQueue<int>();
        queue.Offer("E:\\", 1);

        Assert.False(queue.Offer("e:\\", 2));
        Assert.True(queue.TryTake("E:\\", out var latest));
        Assert.Equal(2, latest);
    }

    [Fact]
    public void Peeking_sees_the_newest_value_without_taking_it()
    {
        var queue = new LatestOnlyQueue<int>();
        Assert.False(queue.TryPeek("E:\\", out _));

        queue.Offer("E:\\", 1);
        queue.Offer("E:\\", 2);

        Assert.True(queue.TryPeek("E:\\", out var seen));
        Assert.Equal(2, seen);
        Assert.True(queue.TryTake("E:\\", out _));   // still there to take
    }

    [Fact]
    public void Playlists_added_one_at_a_time_during_a_burst_all_survive()
    {
        // The sync adds each playlist on top of the newest published list. Building on the device's own
        // list instead - which a queued update hasn't touched yet - would keep only the last playlist.
        var queue = new LatestOnlyQueue<IReadOnlyList<string>>();
        IReadOnlyList<string> shown = [];

        foreach (var name in new[] { "Kylie", "Deus Ex", "Half-Life" })
        {
            var basis = queue.TryPeek("E:\\", out var pending) ? pending : shown;
            queue.Offer("E:\\", [.. basis, name]);
        }

        Assert.True(queue.TryTake("E:\\", out var latest));
        Assert.Equal(["Kylie", "Deus Ex", "Half-Life"], latest);
    }

    [Fact]
    public async Task Offers_from_many_threads_ask_for_exactly_one_dispatch()
    {
        var queue = new LatestOnlyQueue<int>();
        int dispatches = 0;

        await Task.WhenAll(Enumerable.Range(0, 64).Select(i => Task.Run(() =>
        {
            if (queue.Offer("E:\\", i))
            {
                Interlocked.Increment(ref dispatches);
            }
        })));

        Assert.Equal(1, dispatches);
        Assert.True(queue.TryTake("E:\\", out _));
    }
}
