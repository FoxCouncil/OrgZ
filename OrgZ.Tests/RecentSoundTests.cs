// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.AudioOutput;

namespace OrgZ.Tests;

/// <summary>
/// The sound an output with no pause of its own keeps for the resume. One byte out of place
/// there is noise after every pause, and the tests that play through a real output play
/// silence, where no order can be wrong.
/// </summary>
public sealed class RecentSoundTests
{
    [Fact]
    public void It_gives_back_exactly_the_last_bytes_whatever_the_sizes_of_the_writes()
    {
        var random = new Random(20261201);

        foreach (var capacity in new[] { 1, 7, 64, 1000 })
        {
            var recent = new RecentSound(capacity);
            var all = new List<byte>();

            for (var step = 0; step < 500; step++)
            {
                // Small ones, ones that end exactly at the limit, and ones larger than all that is kept.
                var piece = new byte[step % 10 == 0 ? capacity : random.Next(0, (capacity * 2) + 2)];
                random.NextBytes(piece);
                recent.Write(piece);
                all.AddRange(piece);

                var kept = Math.Min(capacity, all.Count);
                foreach (var count in new[] { 0, 1, random.Next(0, capacity + 1), capacity, capacity + 5 })
                {
                    Assert.Equal(all.TakeLast(Math.Min(count, kept)).ToArray(), recent.Last(count));
                }
            }
        }
    }

    [Fact]
    public void After_a_clear_it_holds_only_what_was_written_since()
    {
        var recent = new RecentSound(8);
        recent.Write([1, 2, 3, 4, 5]);

        recent.Clear();
        Assert.Empty(recent.Last(8));

        recent.Write([6, 7]);
        Assert.Equal(new byte[] { 6, 7 }, recent.Last(8));
    }

    [Fact]
    public void With_no_room_it_keeps_nothing()
    {
        var recent = new RecentSound(0);
        recent.Write([1, 2, 3]);

        Assert.Empty(recent.Last(3));
    }
}
