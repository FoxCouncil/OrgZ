// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.AudioOutput;

namespace OrgZ.Tests;

/// <summary>
/// The output manager asks every provider for its devices on a five-second timer, to notice
/// a device that was plugged in or went away. The tests stand in a provider and run the
/// timer's own callback.
/// </summary>
public class AudioOutputManagerTests
{
    private sealed class StandInProvider : IAudioSinkProvider
    {
        private int _inside;
        private int _mostAtOnce;

        public string ProviderId => "stand-in";
        public string ProviderName => "Stand-in";
        public bool IsSupported => true;

        public event EventHandler? DevicesChanged
        {
            add { }
            remove { }
        }

        /// <summary>What the provider reports. Set from the test thread between polls.</summary>
        public List<string> DeviceIds { get; set; } = [];

        /// <summary>When set, an enumeration waits here: a sound server that is slow to answer.</summary>
        public ManualResetEventSlim? Hold { get; set; }

        public ManualResetEventSlim Entered { get; } = new();

        public int MostAtOnce => _mostAtOnce;

        public IReadOnlyList<AudioDeviceInfo> EnumerateDevices()
        {
            var now = Interlocked.Increment(ref _inside);
            int seen;
            while (now > (seen = _mostAtOnce) && Interlocked.CompareExchange(ref _mostAtOnce, now, seen) != seen)
            {
            }

            Entered.Set();
            Hold?.Wait(TimeSpan.FromSeconds(20));
            Interlocked.Decrement(ref _inside);

            return [.. DeviceIds.Select(id => new AudioDeviceInfo
            {
                DeviceId = id,
                DisplayName = id,
                ProviderId = ProviderId,
                ProviderName = ProviderName,
                IsAvailable = true,
            })];
        }

        public IAudioSink CreateSink(AudioDeviceInfo device) => throw new NotSupportedException();
    }

    /// <summary>
    /// The timer fires whether or not its last tick has finished. A provider that is slow to
    /// answer is not asked a second time on a second thread while the first is still waiting.
    /// </summary>
    [Fact]
    public void A_poll_does_not_start_while_the_last_one_is_still_running()
    {
        using var manager = new AudioOutputManager();
        using var hold = new ManualResetEventSlim();
        var provider = new StandInProvider { Hold = hold };
        manager.UseOnlyProvidersForScreenshots(provider);

        var first = new Thread(manager.PollForChanges) { IsBackground = true };
        first.Start();
        Assert.True(provider.Entered.Wait(TimeSpan.FromSeconds(10)), "The first poll did not reach the provider");

        var second = new Thread(manager.PollForChanges) { IsBackground = true };
        second.Start();
        var secondCameBack = second.Join(TimeSpan.FromSeconds(2));

        hold.Set();
        first.Join(TimeSpan.FromSeconds(10));
        second.Join(TimeSpan.FromSeconds(10));

        Assert.True(secondCameBack, "The second poll waited behind the first");
        Assert.Equal(1, provider.MostAtOnce);
    }

    [Fact]
    public void A_poll_reports_a_device_that_arrived_or_left_and_nothing_else()
    {
        using var manager = new AudioOutputManager();
        var provider = new StandInProvider { DeviceIds = ["dac"] };
        manager.UseOnlyProvidersForScreenshots(provider);

        var reports = 0;
        manager.DevicesChanged += (_, _) => reports++;

        manager.PollForChanges();
        Assert.Equal(1, reports);

        manager.PollForChanges();
        Assert.Equal(1, reports);

        provider.DeviceIds = ["dac", "headphones"];
        manager.PollForChanges();
        Assert.Equal(2, reports);

        provider.DeviceIds = ["headphones"];
        manager.PollForChanges();
        Assert.Equal(3, reports);

        manager.PollForChanges();
        Assert.Equal(3, reports);
    }

    /// <summary>A poll that was skipped loses nothing: the next one sees the change.</summary>
    [Fact]
    public void A_change_during_a_slow_poll_is_reported_by_the_next_poll()
    {
        using var manager = new AudioOutputManager();
        using var hold = new ManualResetEventSlim();
        var provider = new StandInProvider { DeviceIds = ["dac"] };
        manager.UseOnlyProvidersForScreenshots(provider);

        var reports = 0;
        manager.DevicesChanged += (_, _) => Interlocked.Increment(ref reports);

        manager.PollForChanges();
        Assert.Equal(1, reports);

        provider.Hold = hold;
        provider.Entered.Reset();
        var slow = new Thread(manager.PollForChanges) { IsBackground = true };
        slow.Start();
        Assert.True(provider.Entered.Wait(TimeSpan.FromSeconds(10)), "The slow poll did not reach the provider");

        manager.PollForChanges();           // skipped: the slow one is still running
        hold.Set();
        slow.Join(TimeSpan.FromSeconds(10));
        provider.Hold = null;

        provider.DeviceIds = ["dac", "headphones"];
        manager.PollForChanges();
        Assert.Equal(2, reports);
    }
}
