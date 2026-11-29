// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using LibVLCSharp.Shared;
using OrgZ.Services.Audiobooks;
using OrgZ.Services.DeviceHelper;
using System.Net.Http;
using Serilog;

namespace OrgZ.ViewModels;

/// <summary>Work the background service does for the window: the hand-off of a sync, and the return to a job that still runs.</summary>
internal partial class MainWindowViewModel
{
    /// <summary>
    /// The LCD title for a job the service was already running when we launched. Pure so
    /// the wording is tested; unknown kinds still read as something rather than crashing
    /// a startup path.
    /// </summary>
    internal static string DescribeResumedJob(Services.DeviceHelper.JobsServiceOps.RunningJob job) => job.Kind switch
    {
        "disc" => "Burning (in progress)",
        "sync" => job.Target is { Length: > 0 } mount ? $"Syncing {mount} (in progress)" : "Syncing (in progress)",
        _ => "Working (in progress)",
    };

    /// <summary>
    /// Reattaches to work the background service kept running while OrgZ was closed: asks
    /// what's in flight, then follows the job's progress file so the LCD picks the
    /// operation back up mid-stream instead of showing an idle window over a live burn.
    /// </summary>
    internal async Task ReattachToServiceJobsAsync()
    {
        try
        {
            var jobs = await Services.DeviceHelper.DeviceHelperClient.RunningJobsAsync();
            if (jobs.Count == 0)
            {
                return;
            }

            // One LCD, so follow the first job; a second running job is rare (the service
            // gates disc and sync to one each) and its result still lands on the device.
            var job = jobs[0];
            _log.Information("Reattaching to service job: {Kind} ({Progress})", job.Kind, job.ProgressPath);

            BeginLcdBusy(DescribeResumedJob(job), "Reconnected");
            _burnWritePhase = job.Kind == "disc";   // a running burn is still uncancellable

            await FollowJobProgressAsync(job, _vmCts.Token);
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "reattach to service jobs failed");
        }
        finally
        {
            _burnWritePhase = false;
            EndLcdBusy();
        }
    }

    private async Task FollowJobProgressAsync(Services.DeviceHelper.JobsServiceOps.RunningJob job, CancellationToken ct)
    {
        if (!File.Exists(job.ProgressPath))
        {
            return;
        }

        using var fs = new FileStream(job.ProgressPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);

        // Cancellation is the VM's lifetime: this loop is started fire-and-forget from
        // LoadAsync, and without the token a service that never reports idle (or a hung
        // RPC) would keep it polling for the rest of the process.
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                // Caught up: the job is still going, so wait for more. Stop once the
                // service says it's idle - that's the authoritative end signal.
                var stillRunning = await Services.DeviceHelper.DeviceHelperClient.RunningJobsAsync();
                if (!stillRunning.Any(j => j.ProgressPath == job.ProgressPath))
                {
                    UpdateMainStatus(job.Kind == "disc" ? "Disc operation finished." : "Sync finished.");
                    return;
                }

                await Task.Delay(500, ct);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                var evt = System.Text.Json.JsonSerializer.Deserialize(line, CdHelperJsonContext.Default.CdHelperEvent);
                if (evt is { Type: "burn-progress" } && evt.TotalDiscSectors > 0)
                {
                    var pct = (double)evt.TotalSectorsWritten / evt.TotalDiscSectors;
                    SetLcdBusy($"Track {evt.TrackNumber}/{evt.TrackCount} — {(int)(pct * 100)}%", pct);
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // A sync job writes a different event shape; the reattach still shows
                // its LCD title and completion, just without a percentage.
            }
        }
    }

    /// <summary>
    /// Offers a multi-track sync to the background service, which owns the work from
    /// there - it keeps running if the GUI closes. Opt-in via Settings > Services
    /// (OrgZ.Services.KeepAlive.IPodSync, read by the caller and passed in - keeps this
    /// free of global state); any refusal returns false and the caller syncs in-process
    /// exactly as before.
    /// </summary>
    internal static async Task<bool> TryHandOffSyncToServiceAsync(string mountPath, IReadOnlyList<MediaItem> tracks, Func<string, IReadOnlyList<string>, Task<bool>> handOff, bool keepAliveEnabled)
    {
        if (!keepAliveEnabled)
        {
            return false;
        }

        var ids = tracks.Select(t => t.Id).Where(id => !string.IsNullOrEmpty(id)).ToList();
        if (ids.Count == 0)
        {
            return false;
        }

        return await handOff(mountPath, ids);
    }
}
