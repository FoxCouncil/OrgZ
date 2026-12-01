// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.AudioOutput;
using OrgZ.Services.AudioVisualization;
using static OrgZ.Tests.EngineKit;

namespace OrgZ.Tests;

/// <summary>
/// One sound after another with no gap. Each frame of each sound holds its own number, and
/// no two sounds share one, so a test can say that the last frame of one sound is followed
/// by the first of the next, and what each was changed to on its way. The engine, the bus
/// and the tap are the real ones.
/// </summary>
public sealed class GaplessPlaybackTests : IDisposable
{
    private const int FirstOfB = 1_000_000;
    private const int FirstOfC = 2_000_000;

    // A length that is no whole number of the 50 ms the bus collects and the engine reads:
    // at the end of the sound both hold a piece that is smaller.
    private const int Odd = (Rate / 2) + 137;

    private static readonly TrackSound Doubled = new(Normalization: 2f);
    private static readonly TrackSound Tripled = new(Normalization: 3f);

    private readonly AudioSinkBus _bus = new();
    private readonly AudioTap _tap;
    private readonly FrameSink _sink = new();
    private readonly PcmPlaybackEngine _engine;

    // What the engine told, in order: "next A>B", "end B", "error B: why", "time A".
    private readonly List<string> _told = [];
    private int _framesWhenTold;

    public GaplessPlaybackTests()
    {
        _tap = new AudioTap(_bus);
        _bus.Add(_sink);
        _engine = new PcmPlaybackEngine(_bus, _tap);
        _engine.NextStarted += (ended, started) =>
        {
            _framesWhenTold = _sink.Everything().Count;
            Tell($"next {Name(ended)}>{Name(started)}");
        };
        _engine.EndReached += source => Tell($"end {Name(source)}");
        _engine.EncounteredError += (source, message) => Tell($"error {Name(source)}: {message}");
        _engine.TimeChanged += (source, ms) => Tell($"time {Name(source)} {ms}");
    }

    public void Dispose()
    {
        _engine.Dispose();
        _tap.Dispose();
        _bus.Dispose();
    }

    private static string Name(PlaybackSource source) => ((NumberedSource)source).Name;

    private void Tell(string text)
    {
        lock (_told)
        {
            _told.Add(text);
        }
    }

    private List<string> Told(bool times = false)
    {
        lock (_told)
        {
            return [.. _told.Where(text => times || !text.StartsWith("time ", StringComparison.Ordinal))];
        }
    }

    private void WaitForTold(string text) => WaitFor(() => Told().Contains(text), $"\"{text}\" (told: {string.Join(", ", Told())})");

    private static NumberedSource A(int frames = Odd) => new(frames) { Name = "A" };

    private static NumberedSource B(int frames = Odd) => new(frames) { Name = "B", First = FirstOfB };

    private static NumberedSource C(int frames = Odd) => new(frames) { Name = "C", First = FirstOfC };

    private static List<int> Run(int first, int count, int times = 1) => [.. Enumerable.Range(first, count).Select(frame => frame * times)];

    private bool Heard(int frame) => _sink.Everything().Contains(frame);

    // ── The join ──────────────────────────────────────────────

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 400)]
    [InlineData(false, 400)]
    public void The_last_frame_of_one_sound_is_followed_by_the_first_of_the_next_and_the_outputs_play_on(bool lengthKnown, int readAheadMs)
    {
        var a = A();
        var b = B();
        a.Duration = lengthKnown ? Odd * 1000 / Rate : null;
        b.ReadAhead = readAheadMs;

        _engine.Play(a);
        Assert.True(_engine.SetNext(a, b));
        var flushes = _sink.Flushes;
        WaitForTold("end B");

        Assert.Equal([.. Run(0, Odd), .. Run(FirstOfB, Odd)], _sink.Everything());
        Assert.Equal(["next A>B", "end B"], Told());

        // Not emptied, not waited for, not opened again, until the end of the last one.
        Assert.Equal(flushes, _sink.Flushes);
        Assert.Equal(1, _sink.Drains);
        Assert.Equal([Format], _sink.Opened);

        Assert.Equal((1, 1), (a.Opens, a.Closes));
        Assert.Equal((1, 1), (b.Opens, b.Closes));
        Assert.False(_engine.IsActive);
        Assert.Same(b, _engine.Source);
    }

    [Fact]
    public void Each_sound_of_a_row_can_be_named_when_the_one_before_it_has_started()
    {
        NumberedSource[] row = [A(Odd), B(Odd / 2), C(Odd), new(Odd / 3) { Name = "D", First = 3_000_000 }, new(Odd) { Name = "E", First = 4_000_000 }];
        _engine.NextStarted += (_, started) =>
        {
            var at = Array.IndexOf(row, started);
            if (at + 1 < row.Length)
            {
                Assert.True(_engine.SetNext(started, row[at + 1]));
            }
        };

        _engine.Play(row[0]);
        Assert.True(_engine.SetNext(row[0], row[1]));
        WaitForTold("end E");

        Assert.Equal(["next A>B", "next B>C", "next C>D", "next D>E", "end E"], Told());
        Assert.Equal([.. Run(0, Odd), .. Run(FirstOfB, Odd / 2), .. Run(FirstOfC, Odd), .. Run(3_000_000, Odd / 3), .. Run(4_000_000, Odd)], _sink.Everything());
        Assert.All(row, source => Assert.Equal(1, source.Closes));
    }

    [Fact]
    public void A_next_sound_with_a_start_position_starts_there()
    {
        var a = A();
        var b = B(Rate * 2);

        _engine.Play(a);
        _engine.SetNext(a, b, startMs: 1500);
        WaitForTold("end B");

        Assert.Equal([.. Run(0, Odd), .. Run(FirstOfB + (Rate * 3 / 2), Rate / 2)], _sink.Everything());
        Assert.Equal(2000, _engine.TimeMs);
    }

    [Fact]
    public void The_positions_that_are_told_are_of_the_sound_that_is_heard()
    {
        _sink.Depth = TimeSpan.FromMilliseconds(300);
        var a = A(Rate);
        var b = B(Rate);

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitForTold("end B");

        var told = Told(times: true);
        var change = told.IndexOf("next A>B");
        Assert.All(told[..change], text => Assert.StartsWith("time A ", text));
        Assert.All(told[(change + 1)..^1], text => Assert.StartsWith("time B ", text));

        // The new position counts from the first frame of the new sound, so it starts with
        // what the outputs hold of it, the way it does for a sound that plays alone.
        int[] ofB = [.. told[(change + 1)..^1].Select(text => int.Parse(text["time B ".Length..]))];
        Assert.InRange(ofB[0], 300, 450);
        Assert.Equal(1000, ofB[^1]);
        Assert.Equal([.. ofB.Order()], ofB);
    }

    // ── When the next sound is opened ─────────────────────────

    [Fact]
    public void The_next_sound_is_opened_near_the_end_and_not_before()
    {
        var a = A(Rate * 3);
        a.Duration = 3000;
        var b = B();
        b.OpenAhead = 1000;

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitFor(() => _sink.Everything().Count > Rate * 3 / 2, "a second and a half of sound");
        Assert.Equal(0, b.Opens);

        WaitFor(() => Volatile.Read(ref b.Opens) == 1, "the next sound to be opened");
        Assert.InRange(_sink.Everything().Count, Rate * 19 / 10, Rate * 25 / 10);
        Assert.True(_engine.TimeMs < 2600, "the next sound was opened only at the end");
    }

    [Fact]
    public void While_the_end_waits_for_a_slow_next_sound_the_outputs_have_all_of_the_old_one()
    {
        var a = A();   // its length is not known, so the next one is opened at its end
        var b = B();
        b.ReadGate = new ManualResetEventSlim();

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitFor(() => _sink.Everything().Count == Odd, "every frame of the first sound, with the second held back");

        b.ReadGate.Set();
        WaitForTold("end B");
        Assert.Equal([.. Run(0, Odd), .. Run(FirstOfB, Odd)], _sink.Everything());
        Assert.Equal(["next A>B", "end B"], Told());
    }

    [Fact]
    public void A_next_sound_that_takes_too_long_is_given_up_and_the_end_is_told()
    {
        var a = A();
        var b = B();
        b.ReadGate = new ManualResetEventSlim();

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitForTold("end A");

        Assert.Equal(["end A"], Told());
        Assert.Equal(Run(0, Odd), _sink.Everything());
        Assert.Equal(1, b.Closes);
        Assert.False(_engine.IsActive);
    }

    public enum Bad
    {
        CannotBeOpened,
        BreaksOffAtOnce,
        ThrowsAtOnce,
        IsEmpty,
    }

    [Theory]
    [InlineData(Bad.CannotBeOpened)]
    [InlineData(Bad.BreaksOffAtOnce)]
    [InlineData(Bad.ThrowsAtOnce)]
    [InlineData(Bad.IsEmpty)]
    public void When_the_next_sound_cannot_be_played_the_first_one_ends_as_if_it_were_the_last(Bad bad)
    {
        var a = A();
        var b = B(bad == Bad.IsEmpty ? 0 : Odd);
        b.OpenFailure = bad == Bad.CannotBeOpened ? "no disc in the drive" : null;
        b.FailAtFrame = bad == Bad.BreaksOffAtOnce ? 0 : -1;
        b.ThrowAtFrame = bad == Bad.ThrowsAtOnce ? 0 : -1;

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitForTold("end A");

        // No error is told: the one who starts it next the plain way is told.
        Assert.Equal(["end A"], Told());
        Assert.Equal(Run(0, Odd), _sink.Everything());
        Assert.Equal(1, _sink.Drains);
        Assert.Equal(bad == Bad.CannotBeOpened ? 0 : 1, b.Closes);
    }

    [Fact]
    public void When_the_first_sound_breaks_off_that_is_told_and_nothing_follows()
    {
        var a = A(Rate);
        a.Duration = 1000;   // near its end from the start: the next one is open
        a.FailAtFrame = Odd;
        var b = B();

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitFor(() => Volatile.Read(ref b.Opens) == 1, "the next sound to be opened");
        WaitForTold("error A: the sound broke off");

        Assert.Equal(["error A: the sound broke off"], Told());
        Assert.Equal(Run(0, Odd), _sink.Everything());
        Assert.Equal(1, b.Closes);
    }

    // ── How each one is to sound ──────────────────────────────

    /// <summary>With the length known, the next sound is open before the end: nothing waits there, and the bus still holds a piece of the old one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_way_a_sound_is_to_sound_changes_at_its_first_frame(bool lengthKnown)
    {
        var a = A();
        a.Duration = lengthKnown ? Odd * 1000 / Rate : null;
        var b = B();

        _engine.Play(a, sound: Doubled);
        _engine.SetNext(a, b, sound: Tripled);
        WaitForTold("end B");

        Assert.Equal([.. Run(0, Odd, 2), .. Run(FirstOfB, Odd, 3)], _sink.Everything());
        Assert.Equal(1, _sink.Drains);
    }

    [Fact]
    public void A_change_of_how_the_next_one_is_to_sound_is_not_heard_in_the_one_that_plays()
    {
        var a = A();
        var b = B();

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitFor(() => _sink.Everything().Count > 0, "the first sound");
        _engine.SetSound(b, Tripled);
        WaitForTold("end B");

        Assert.Equal([.. Run(0, Odd), .. Run(FirstOfB, Odd, 3)], _sink.Everything());
    }

    [Fact]
    public void Until_the_change_is_told_a_new_way_for_the_old_sound_is_not_heard_in_the_new_one()
    {
        _sink.Depth = TimeSpan.FromSeconds(1);
        var a = A();
        var b = B(Rate * 3);

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitFor(() => Heard(FirstOfB), "the next sound at the output");

        _engine.SetSound(a, Doubled);
        var atChange = _sink.Everything().Count;
        WaitFor(() => _sink.Everything().Count > atChange + (Rate / 4), "more of the next sound");
        Assert.Empty(Told());
        var heard = _sink.Everything();
        Assert.Equal([.. Run(0, Odd), .. Run(FirstOfB, heard.Count - Odd)], heard);

        _engine.SetSound(b, Tripled);
        WaitForTold("end B");
        Assert.Equal((FirstOfB + (Rate * 3) - 1) * 3, _sink.Everything()[^1]);
    }

    // ── Two formats ───────────────────────────────────────────

    [Fact]
    public void Between_two_formats_the_first_sound_is_played_out_and_every_frame_of_both_is_heard()
    {
        var rates = new List<int>();
        _tap.RawFrameAvailable += frame =>
        {
            lock (rates)
            {
                rates.Add(frame.SampleRate);
            }
        };
        _sink.Depth = TimeSpan.FromSeconds(5);   // not waited for: the drain has played everything out
        var a = A();
        var b = B(Rate);
        b.SampleRate = Rate * 2;

        _engine.Play(a, sound: Doubled);
        _engine.SetNext(a, b, sound: Tripled);
        WaitForTold("next A>B");
        Assert.InRange(_framesWhenTold, Odd, Odd + (Rate / 5));
        WaitForTold("end B");

        Assert.Equal([.. Run(0, Odd, 2), .. Run(FirstOfB, Rate, 3)], _sink.Everything());
        Assert.Equal(["next A>B", "end B"], Told());
        Assert.Equal([Rate, Rate * 2], _sink.Opened.Select(format => format.SampleRate));
        Assert.Equal(2, _sink.Drains);
        Assert.Equal(500, _engine.TimeMs);
        lock (rates)
        {
            Assert.Equal([Rate, Rate * 2], rates.Distinct());
        }
    }

    // ── When the change is told ───────────────────────────────

    [Fact]
    public void The_change_is_told_when_the_outputs_have_played_out_the_old_sound()
    {
        _sink.Depth = TimeSpan.FromMilliseconds(600);
        var a = A();
        var b = B(Rate * 2);

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitFor(() => Heard(FirstOfB), "the next sound at the output");

        // The outputs still play the first sound: for everybody else, it is the one that plays.
        Assert.Empty(Told());
        Assert.Same(a, _engine.Source);
        Assert.InRange(_engine.TimeMs, (Odd * 1000 / Rate) - 1, Odd * 1000 / Rate);

        WaitForTold("next A>B");
        Assert.InRange(_framesWhenTold - Odd, Rate * 6 / 10 - (Rate / 10), Rate * 8 / 10);
        Assert.Same(b, _engine.Source);
        Assert.InRange(_engine.TimeMs, 600, 1200);
    }

    [Fact]
    public void A_next_sound_shorter_than_what_the_outputs_hold_is_told_as_started_and_then_as_ended()
    {
        _sink.Depth = TimeSpan.FromSeconds(5);
        var a = A();
        var b = B(Rate / 5);

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitForTold("end B");

        Assert.Equal(["next A>B", "end B"], Told());
        Assert.Equal([.. Run(0, Odd), .. Run(FirstOfB, Rate / 5)], _sink.Everything());
        Assert.Equal(200, _engine.TimeMs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_next_sound_that_fails_before_its_start_was_told_is_told_as_started_and_then_as_failed(bool throws)
    {
        _sink.Depth = TimeSpan.FromSeconds(5);
        var a = A();
        var b = B(Rate);
        if (throws)
        {
            b.ThrowAtFrame = Rate / 5;
        }
        else
        {
            b.FailAtFrame = Rate / 5;
        }

        _engine.Play(a);
        _engine.SetNext(a, b);
        var error = throws ? "error B: the cable is out" : "error B: the sound broke off";
        WaitForTold(error);

        Assert.Equal(["next A>B", error], Told());
        Assert.Equal((1, 1), (b.Opens, b.Closes));
        Assert.False(_engine.IsActive);
    }

    [Fact]
    public void A_seek_before_the_change_is_told_goes_back_into_the_old_sound_and_the_next_follows_it_again()
    {
        _sink.Depth = TimeSpan.FromSeconds(2);
        var a = A(Rate);
        var b = B();

        _engine.Play(a, sound: Doubled);
        _engine.SetNext(a, b, sound: Tripled);
        WaitFor(() => Heard(FirstOfB * 3), "the next sound at the output");

        _engine.SeekMs(500);
        Assert.Same(a, _engine.Source);
        Assert.Empty(Told());
        WaitForTold("end B");

        Assert.Equal([.. Run(Rate / 2, Rate / 2, 2), .. Run(FirstOfB, Odd, 3)], _sink.Frames());
        Assert.Equal(["next A>B", "end B"], Told());
        Assert.Equal((2, 2), (b.Opens, b.Closes));
        Assert.Equal((2, 2), (a.Opens, a.Closes));
    }

    // ── Seek, stop, pause ─────────────────────────────────────

    [Fact]
    public void A_seek_away_from_the_end_closes_the_next_sound_and_it_is_opened_again_near_the_end()
    {
        var a = A(Rate * 4);
        a.Duration = 4000;
        var b = B();
        b.OpenAhead = 1000;

        _engine.Play(a, startMs: 3200);
        _engine.SetNext(a, b);
        WaitFor(() => Volatile.Read(ref b.Opens) == 1, "the next sound to be opened");

        _engine.SeekMs(500);
        Assert.Equal(1, b.Closes);
        WaitFor(() => _sink.Frames().Count > Rate / 2, "half a second of sound after the seek");
        Assert.Equal(1, b.Opens);

        _engine.SeekMs(3500);
        WaitForTold("end B");
        Assert.Equal([.. Run(Rate * 7 / 2, Rate / 2), .. Run(FirstOfB, Odd)], _sink.Frames());
        Assert.Equal((2, 2), (b.Opens, b.Closes));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_stop_closes_the_next_sound_whether_it_was_only_open_or_already_at_the_outputs(bool atTheOutputs)
    {
        _sink.Depth = TimeSpan.FromSeconds(5);
        var a = A(atTheOutputs ? Odd : Rate * 5);
        a.Duration = 1000;
        var b = B(Rate * 5);

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitFor(() => atTheOutputs ? Heard(FirstOfB) : Volatile.Read(ref b.Opens) == 1, "the next sound");

        _engine.Stop();
        Assert.Equal((1, 1), (a.Closes, b.Closes));
        var after = _sink.Everything().Count;
        Thread.Sleep(300);

        Assert.Equal(after, _sink.Everything().Count);
        Assert.Empty(_sink.Frames());
        Assert.Empty(Told());
        Assert.Null(_engine.Source);
    }

    [Fact]
    public void Another_sound_that_is_started_drops_what_was_to_follow()
    {
        var a = A(Rate * 5);
        a.Duration = 1000;
        var b = B();
        var c = C();

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitFor(() => Volatile.Read(ref b.Opens) == 1, "the next sound to be opened");

        _engine.Play(c);
        WaitForTold("end C");

        Assert.Equal(Run(FirstOfC, Odd), _sink.Frames());
        Assert.Equal(["end C"], Told());
        Assert.Equal(1, b.Closes);
    }

    [Fact]
    public void Pauses_around_the_join_lose_no_frame_and_repeat_none()
    {
        _sink.Depth = TimeSpan.FromMilliseconds(400);
        var a = A(Rate);
        var b = B(Rate);

        _engine.Play(a);
        _engine.SetNext(a, b);

        // One pause just before the join, one after it and before it is told, one after that.
        foreach (var at in new[] { Rate * 9 / 10, Rate * 11 / 10, Rate * 17 / 10 })
        {
            WaitFor(() => _sink.Everything().Count >= at, $"frame {at}");
            _engine.Pause();
            Thread.Sleep(150);   // a write that was on its way lands
            var held = _sink.Everything().Count;
            var told = Told().Count;
            Thread.Sleep(400);
            Assert.Equal(held, _sink.Everything().Count);
            Assert.Equal(told, Told().Count);
            Assert.True(_engine.IsPaused);
            _engine.Resume();
        }

        WaitForTold("end B");
        Assert.Equal([.. Run(0, Rate), .. Run(FirstOfB, Rate)], _sink.Everything());
        Assert.Equal(["next A>B", "end B"], Told());
    }

    // ── Naming another one ────────────────────────────────────

    [Fact]
    public void Another_next_sound_takes_the_place_of_the_first_that_was_named_which_is_closed()
    {
        var a = A();
        a.Duration = Odd * 1000 / Rate;
        var b = B();
        var c = C();

        _engine.Play(a);
        Assert.True(_engine.SetNext(a, b));
        WaitFor(() => Volatile.Read(ref b.Opens) == 1, "the first that was named to be opened");
        Assert.True(_engine.SetNext(a, c));
        Assert.Equal(1, b.Closes);
        WaitForTold("end C");

        Assert.Equal([.. Run(0, Odd), .. Run(FirstOfC, Odd)], _sink.Everything());
        Assert.Equal(["next A>C", "end C"], Told());
    }

    [Fact]
    public void With_nothing_named_any_more_the_sound_ends()
    {
        var a = A();
        a.Duration = Odd * 1000 / Rate;
        var b = B();

        _engine.Play(a);
        Assert.True(_engine.SetNext(a, b));
        WaitFor(() => Volatile.Read(ref b.Opens) == 1, "the next sound to be opened");
        Assert.True(_engine.SetNext(a, null));
        WaitForTold("end A");

        Assert.Equal(Run(0, Odd), _sink.Everything());
        Assert.Equal(["end A"], Told());
        Assert.Equal(1, b.Closes);
    }

    [Fact]
    public void Another_one_can_be_named_while_the_end_waits_for_a_slow_one()
    {
        var a = A();
        var b = B();
        b.ReadGate = new ManualResetEventSlim();
        var c = C();

        _engine.Play(a);
        _engine.SetNext(a, b);
        WaitFor(() => _sink.Everything().Count == Odd, "every frame of the first sound");

        Assert.True(_engine.SetNext(a, c));
        WaitForTold("end C");

        Assert.Equal([.. Run(0, Odd), .. Run(FirstOfC, Odd)], _sink.Everything());
        Assert.Equal(["next A>C", "end C"], Told());
        Assert.Equal(1, b.Closes);
    }

    [Fact]
    public void What_follows_can_be_named_only_for_the_sound_that_plays_and_only_until_the_join()
    {
        _sink.Depth = TimeSpan.FromMilliseconds(600);
        var a = A();
        var b = B(Rate);
        var c = C();

        Assert.False(_engine.SetNext(a, b), "nothing plays");

        _engine.Play(a);
        Assert.False(_engine.SetNext(b, c), "another sound plays");
        Assert.True(_engine.SetNext(a, b));

        WaitFor(() => Heard(FirstOfB), "the next sound at the output");
        Assert.False(_engine.SetNext(a, c), "the engine has gone on");
        Assert.False(_engine.SetNext(a, null), "the engine has gone on");
        Assert.False(_engine.SetNext(b, c), "the change has not been told");

        WaitForTold("next A>B");
        Assert.False(_engine.SetNext(a, c), "that sound is over");

        WaitForTold("end B");
        Assert.False(_engine.SetNext(b, c), "playback is over");
        Assert.Equal(0, c.Opens);
        Assert.Equal(["next A>B", "end B"], Told());
    }
}
