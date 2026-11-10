// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.DeviceHelper;
using OrgZ.ViewModels;

namespace OrgZ.Tests;

/// <summary>
/// The service's sync-run op and the GUI's hand-off gate. Verification proves
/// accept/execute; adversarial cases attack hostile payloads, the single-sync gate
/// (concurrent writers corrupt an iPod database), and the opt-in gate.
/// </summary>
[Collection(ServiceOpsCollection.Name)]
public class SyncServiceOpsTests
{
    private static DeviceHelperProtocol.Request SyncRun(string? payload)
        => new(DeviceHelperProtocol.Version, SyncServiceOps.OpSyncRun, MountPath: "", Generation: null, PayloadJson: payload);

    private static MediaItem Track(string id) => new() { Id = id, Kind = MediaKind.Music, Title = id };

    // ── Payload parsing ───────────────────────────────────────

    [Fact]
    public void Valid_payload_parses_case_insensitively()
    {
        var p = SyncServiceOps.ParsePayload("""{"mountPath":"E:\\","progressPath":"p.jsonl","mediaIds":["a","b"]}""");
        Assert.NotNull(p);
        Assert.Equal(@"E:\", p!.MountPath);
        Assert.Equal(2, p.MediaIds.Count);

        Assert.NotNull(SyncServiceOps.ParsePayload("""{"MountPath":"E:\\","ProgressPath":"p","MediaIds":["a"]}"""));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("{}")]
    [InlineData("""{"mountPath":"E:\\","progressPath":"p"}""")]
    [InlineData("""{"mountPath":"E:\\","progressPath":"p","mediaIds":[]}""")]
    [InlineData("""{"mountPath":"","progressPath":"p","mediaIds":["a"]}""")]
    [InlineData("""{"mountPath":"E:\\","progressPath":"  ","mediaIds":["a"]}""")]
    public void Hostile_or_incomplete_payloads_parse_to_null(string? payload)
    {
        Assert.Null(SyncServiceOps.ParsePayload(payload));
    }

    // ── The op ────────────────────────────────────────────────

    [Fact]
    public void Garbage_payload_is_refused()
    {
        var resp = SyncServiceOps.HandleSyncRun(SyncRun("nope"));
        Assert.False(resp.Ok);
        Assert.Contains("mediaIds", resp.Error);
    }

    [Fact]
    public async Task Second_sync_is_refused_while_one_runs_and_accepted_after()
    {
        var release = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        var original = SyncServiceOps.Runner;

        try
        {
            SyncServiceOps.Runner = _ => Task.Run(() => { started.Set(); release.Wait(TimeSpan.FromSeconds(10)); });
            const string payload = """{"mountPath":"E:\\","progressPath":"p.jsonl","mediaIds":["a"]}""";

            Assert.True(SyncServiceOps.HandleSyncRun(SyncRun(payload)).Ok);
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)), "runner never started");

            var second = SyncServiceOps.HandleSyncRun(SyncRun(payload));
            Assert.False(second.Ok);
            Assert.Contains("already running", second.Error);

            release.Set();

            var accepted = false;
            for (int i = 0; i < 100 && !accepted; i++)
            {
                await Task.Delay(50);
                accepted = SyncServiceOps.HandleSyncRun(SyncRun(payload)).Ok;
            }

            Assert.True(accepted, "gate never released");
        }
        finally
        {
            release.Set();
            SyncServiceOps.Runner = original;
        }
    }

    // ── The files the database points at ──────────────────────
    //
    // The service checks who owns the library database. Its rows are still only text: a row
    // can name any file on the machine, and the service opens it as LocalSystem.

    [Fact]
    public void Tracks_whose_file_the_owner_could_not_read_are_split_off()
    {
        var mine = new MediaItem { Id = "a", Kind = MediaKind.Music, FilePath = @"C:\Users\me\Music\a.mp3" };
        var theirs = new MediaItem { Id = "b", Kind = MediaKind.Music, FilePath = @"C:\Windows\System32\config\SAM" };
        var alsoMine = new MediaItem { Id = "c", Kind = MediaKind.Music, FilePath = @"C:\Users\me\Music\c.flac" };

        var (allowed, refused) = SyncServiceOps.SplitByOwnership([mine, theirs, alsoMine],
            path => path!.StartsWith(@"C:\Users\me\", StringComparison.Ordinal));

        Assert.Equal([mine, alsoMine], allowed);
        Assert.Equal([theirs], refused);
    }

    [Fact]
    public void Every_track_is_asked_about_by_its_file_path()
    {
        var asked = new List<string?>();
        var tracks = new[]
        {
            new MediaItem { Id = "a", Kind = MediaKind.Music, FilePath = @"C:\a.mp3" },
            new MediaItem { Id = "b", Kind = MediaKind.Music, FilePath = null },
        };

        var (allowed, refused) = SyncServiceOps.SplitByOwnership(tracks, path =>
        {
            asked.Add(path);
            return path is not null;
        });

        Assert.Equal([@"C:\a.mp3", null], asked);
        Assert.Single(allowed);
        Assert.Single(refused);
    }

    [Fact]
    public void A_refusal_names_no_path_and_no_account()
    {
        // The detail goes to the log. The progress file is read by the GUI and shown as is.
        Assert.DoesNotContain("S-1-", SyncServiceOps.RefusedTrackMessage);
        Assert.DoesNotContain(@"\", SyncServiceOps.RefusedTrackMessage);
    }

    // ── GUI hand-off gate ─────────────────────────────────────

    [Fact]
    public async Task Hand_off_is_skipped_when_keep_alive_is_off()
    {
        var called = false;

        var handed = await MainWindowViewModel.TryHandOffSyncToServiceAsync(@"E:\", [Track("a")],
            (_, _) => { called = true; return Task.FromResult(true); }, keepAliveEnabled: false);

        Assert.False(handed);
        Assert.False(called);
    }

    [Fact]
    public async Task Hand_off_sends_the_media_ids_when_enabled()
    {
        IReadOnlyList<string>? sent = null;

        var handed = await MainWindowViewModel.TryHandOffSyncToServiceAsync(@"E:\", [Track("a"), Track("b")],
            (_, ids) => { sent = ids; return Task.FromResult(true); }, keepAliveEnabled: true);

        Assert.True(handed);
        Assert.Equal(["a", "b"], sent!);
    }

    [Fact]
    public async Task A_refusing_service_falls_back_to_in_process()
    {
        var handed = await MainWindowViewModel.TryHandOffSyncToServiceAsync(@"E:\", [Track("a")],
            (_, _) => Task.FromResult(false), keepAliveEnabled: true);

        Assert.False(handed);
    }

    [Fact]
    public async Task Tracks_without_ids_never_reach_the_service()
    {
        var called = false;

        var handed = await MainWindowViewModel.TryHandOffSyncToServiceAsync(@"E:\", [new MediaItem { Id = "", Kind = MediaKind.Music }],
            (_, _) => { called = true; return Task.FromResult(true); }, keepAliveEnabled: true);

        Assert.False(handed);
        Assert.False(called);
    }
}
